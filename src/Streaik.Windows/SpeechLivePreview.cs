using System.Threading.Channels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace Streaik.Windows;

// Transport receives and saves every chunk even if the decoder, dispatcher, or playback engine fails.
internal sealed class SpeechLivePreview(DispatcherQueue dispatcher, MediaPlayerElement? element = null) : IDisposable
{
    public SpeechLivePreview(MediaPlayerElement element) : this(element.DispatcherQueue, element) { }

    private readonly Channel<(byte[] Bytes, TimeSpan Start, TimeSpan Duration)> _samples = Channel.CreateUnbounded<(byte[], TimeSpan, TimeSpan)>();
    private readonly TaskCompletionSource<bool> _playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<bool> Playback => _playback.Task;
    private SpeechPreviewDecoder? _decoder;
    private MediaStreamSource? _stream;
    private MediaSource? _source;
    private MediaPlayer? _player;
    private volatile bool _disposed, _previewFinished;
    private bool _starting;
    private long _frames;

    public void Append(SpeechChunk chunk)
    {
        if (_disposed || _previewFinished) return;
        try
        {
            _decoder ??= new(QueueSample);
            if (!_decoder.Append(chunk)) Complete();
        }
        catch (Exception) { Complete(); }
    }

    public void Complete()
    {
        _previewFinished = true;
        _samples.Writer.TryComplete();
        if (!_starting) _playback.TrySetResult(false);
    }

    private void QueueSample(SpeechPreviewFormat format, byte[] bytes, int frames)
    {
        if (_disposed || _previewFinished) return;
        var start = _frames * TimeSpan.TicksPerSecond / format.Rate;
        _frames += frames;
        var end = _frames * TimeSpan.TicksPerSecond / format.Rate;
        _samples.Writer.TryWrite((bytes, TimeSpan.FromTicks(start), TimeSpan.FromTicks(end - start)));
        if (_starting) return;
        _starting = true;
        if (!dispatcher.TryEnqueue(() => Start(format))) { Complete(); _playback.TrySetResult(false); }
    }

    private void Start(SpeechPreviewFormat format)
    {
        if (_disposed) return;
        try
        {
            var properties = format.Mp3
                ? AudioEncodingProperties.CreateMp3((uint)format.Rate, (uint)format.Channels, (uint)format.BitRate)
                : AudioEncodingProperties.CreatePcm((uint)format.Rate, (uint)format.Channels, 16);
            _stream = new(new AudioStreamDescriptor(properties)) { CanSeek = false, BufferTime = TimeSpan.FromMilliseconds(200) };
            _stream.Starting += Starting;
            _stream.SampleRequested += SampleRequested;
            _source = MediaSource.CreateFromMediaStreamSource(_stream);
            _player = new() { AutoPlay = false };
            _player.MediaFailed += Failed;
            _player.MediaEnded += Ended;
            _player.Source = _source;
            if (element is not null) { element.SetMediaPlayer(_player); element.Visibility = Visibility.Visible; }
            _player.Play();
        }
        catch (Exception) { Dispose(); }
    }

    private static void Starting(MediaStreamSource sender, MediaStreamSourceStartingEventArgs args) => args.Request.SetActualStartPosition(TimeSpan.Zero);

    private async void SampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
    {
        try
        {
            if (_disposed) return;
            var request = args.Request;
            var deferral = request.GetDeferral();
            try
            {
                if (!await _samples.Reader.WaitToReadAsync().ConfigureAwait(false) || _disposed || !_samples.Reader.TryRead(out var next)) return;
                using var writer = new DataWriter();
                writer.WriteBytes(next.Bytes);
                var sample = MediaStreamSample.CreateFromBuffer(writer.DetachBuffer(), next.Start);
                sample.Duration = next.Duration;
                request.Sample = sample;
            }
            finally { deferral.Complete(); }
        }
        catch (Exception) { if (!_disposed) dispatcher.TryEnqueue(Dispose); }
    }

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) { _playback.TrySetResult(false); dispatcher.TryEnqueue(Dispose); }
    private void Ended(MediaPlayer sender, object args) { _playback.TrySetResult(true); dispatcher.TryEnqueue(Dispose); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _playback.TrySetResult(false);
        Complete();
        while (_samples.Reader.TryRead(out _)) { }
        // Only this preview manipulates its element, and replacement always disposes the old preview first.
        try
        {
            if (_stream is { } stream)
            {
                stream.Starting -= Starting;
                stream.SampleRequested -= SampleRequested;
                _stream = null;
            }
            if (_player is { } player)
            {
                _player = null;
                player.MediaFailed -= Failed;
                player.MediaEnded -= Ended;
                try { element?.SetMediaPlayer(null); player.Source = null; }
                finally { player.Dispose(); }
            }
        }
        catch (Exception) { /* Preview cleanup must not interrupt generation. */ }
        finally
        {
            try { _source?.Dispose(); if (element is not null) element.Visibility = Visibility.Collapsed; }
            catch (Exception) { /* The page can be closing. */ }
            _source = null;
        }
    }
}
