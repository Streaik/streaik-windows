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
internal sealed class SpeechLivePreview(MediaPlayerElement element) : IDisposable
{
    private readonly DispatcherQueue _dispatcher = element.DispatcherQueue;
    private readonly Channel<(byte[] Bytes, TimeSpan Start, TimeSpan Duration)> _samples = Channel.CreateUnbounded<(byte[], TimeSpan, TimeSpan)>();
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
        if (!_dispatcher.TryEnqueue(() => Start(format))) Complete();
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
            element.SetMediaPlayer(_player);
            element.Visibility = Visibility.Visible;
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
        catch (Exception) { if (!_disposed) _dispatcher.TryEnqueue(Dispose); }
    }

    private void Failed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => _dispatcher.TryEnqueue(Dispose);
    private void Ended(MediaPlayer sender, object args) => _dispatcher.TryEnqueue(Dispose);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
                try { element.SetMediaPlayer(null); player.Source = null; }
                finally { player.Dispose(); }
            }
        }
        catch (Exception) { /* Preview cleanup must not interrupt generation. */ }
        finally
        {
            try { _source?.Dispose(); element.Visibility = Visibility.Collapsed; }
            catch (Exception) { /* The page can be closing. */ }
            _source = null;
        }
    }
}
