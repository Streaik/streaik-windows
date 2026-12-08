using System.Collections.ObjectModel;
using Streaik.Client;

namespace Streaik.Windows;

public sealed partial class MainWindow
{
    private sealed record VideoSession(string Profile, string Scope, VideoLibrary Library, CancellationTokenSource Lifetime);
    private VideoSession? _videoSession;
    private readonly ObservableCollection<VideoTileItem> _videoGallery = [];
    private VideoSettings _videoSettings = new();
    private CancellationTokenSource? _videoSubmit;
    private string? _videoError;
    private string? _videoStorageError;
    private bool _loadingVideos;

    private bool CurrentVideoSession(VideoSession session) => !_closed && ReferenceEquals(session, _videoSession);

    private void SyncVideoSession()
    {
        var (profile, scope) = (_edition.Profile, _edition.Gateway?.VideoGatewayScope);
        if (_videoSession is { } previous)
        {
            if (previous.Profile == profile && previous.Scope == scope) return;
            previous.Lifetime.Cancel();
            previous.Lifetime.Dispose();
        }
        _videoSession = null;
        _videoSubmit = null;
        _videoGallery.Clear();
        _videoPrompt = "";
        _videoModelSelection = null;
        _videoReferences.Clear();
        _firstVideoFrame = _lastVideoFrame = null;
        _loadingVideos = false;
        _videoError = _videoStorageError = null;
        _videoSettings = new();
        if (profile is null || scope is null) return;
        try { _videoSettings = _state.ReadVideoSettings(profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _videoStorageError = "Windows could not read your video settings."; }
        var session = new VideoSession(profile, scope, _state.VideoLibrary(profile, scope), CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
        _videoSession = session;
        _ = LoadVideosAsync(session);
    }

    private async Task LoadVideosAsync(VideoSession session)
    {
        _loadingVideos = true;
        var token = session.Lifetime.Token;
        try
        {
            var jobs = await Task.Run(() => session.Library.ListAsync(token), token);
            if (!CurrentVideoSession(session)) return;
            foreach (var job in jobs) _videoGallery.Add(new(job));
            foreach (var job in jobs.Where(job => job.Operation is not null)) _ = PollVideoAsync(session, job);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { if (CurrentVideoSession(session)) _videoStorageError = "Windows could not load saved videos."; }
        finally
        {
            if (CurrentVideoSession(session)) { _loadingVideos = false; _refreshVideoPage?.Invoke(); }
        }
    }

    private async Task SubmitVideoAsync()
    {
        if (!CanSendVideo || _videoSession is not { } session || _edition.Gateway is not { } gateway) return;
        var candidates = VideoModelChoices();
        var selector = candidates.Length > 1 ? SelectorFor(AppAgentRole.SelectModel) : null;
        var endpoint = _preferences.DecisionEndpoint;
        var settings = _videoSettings;
        var draft = CurrentVideoDraft();
        var appDefault = _videoModelSelection is null ? ResolveAppAgent(AppAgentRole.Video)?.Definition : null;
        using var submission = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime.Token);
        var token = submission.Token;
        _videoSubmit = submission;
        _videoError = null;
        var placeholder = new VideoJob(Guid.Empty, DateTimeOffset.UtcNow, "", draft.Prompt);
        SetVideoTile(new(placeholder, selector is not null ? ChoosingModel : "Starting video generation…"));
        _refreshVideoPage?.Invoke();

        var batches = settings.Batches();
        var started = 0;
        try
        {
            var model = candidates[0];
            if (selector is not null)
            {
                var decision = VideoModelSelection.Request(endpoint, selector.Model, selector.Instructions, candidates, draft, settings);
                var result = await gateway.DecideAsync(decision, token);
                model = candidates.First(candidate => candidate.Id == result.Choice);
                if (CurrentVideoSession(session)) SetVideoTile(new(placeholder, "Starting video generation…"));
            }
            var request = appDefault is { Instructions: var instructions } && !string.IsNullOrWhiteSpace(instructions)
                && appDefault.ConfiguredModels.Any(item => item.Type != "decision" && item.Id == model.Id)
                ? draft with { Prompt = $"{instructions}\n\n{draft.Prompt}" } : draft;
            foreach (var count in batches)
            {
                token.ThrowIfCancellationRequested();
                if (_connecting || !ReferenceEquals(gateway, _edition.Gateway)) throw new ClientFailure("The gateway connection changed during submission.");
                var operation = await gateway.StartVideoAsync(model, request, settings, count, token);
                started++;
                var job = new VideoJob(Guid.NewGuid(), DateTimeOffset.UtcNow, model.Id, draft.Prompt, operation);
                job = await SaveVideoJobAsync(session, job, "Windows could not save the video job. It may not resume after closing the app.");
                if (!CurrentVideoSession(session)) return;
                SetVideoTile(new(job));
                _ = PollVideoAsync(session, job);
            }
            if (CurrentVideoSession(session))
            {
                _videoPrompt = "";
                _videoReferences.Clear();
                _firstVideoFrame = _lastVideoFrame = null;
                _refreshVideoReferences?.Invoke();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (CurrentVideoSession(session)) _videoError = Problem(error) + (started > 0
                ? $" Started {started} of {batches.Length} video jobs. Sending again starts the full batch." : "");
        }
        finally
        {
            if (CurrentVideoSession(session))
            {
                _videoSubmit = null;
                var pending = _videoGallery.FirstOrDefault(item => item.Job.Id == Guid.Empty);
                if (pending is not null) _videoGallery.Remove(pending);
                _refreshVideoPage?.Invoke();
            }
        }
    }

    private async Task PollVideoAsync(VideoSession session, VideoJob job)
    {
        var token = session.Lifetime.Token;
        try
        {
            var retrying = false;
            var result = await VideoPolling.WaitAsync(async cancellation =>
            {
                // Pause checks during reconnect; do not send an old operation to a different gateway or account.
                if (_connecting || !CurrentVideoSession(session) || _edition.Gateway is not { } gateway) return new();
                var reply = await gateway.GetVideoStatusAsync(job.Operation!, cancellation);
                return ReferenceEquals(gateway, _edition.Gateway) ? reply : new();
            }, retry =>
            {
                if (retry == retrying) return;
                retrying = retry;
                if (CurrentVideoSession(session)) SetVideoTile(new(job, retry ? "Could not check video status. Retrying…" : null));
            }, token);
            var finished = job with { Operation = null, Videos = result.Videos, Error = result.Error };
            finished = await SaveVideoJobAsync(session, finished, "Windows could not save the video result. It is available for this session.");
            if (CurrentVideoSession(session))
            {
                SetVideoTile(new(finished));
                _refreshVideoPage?.Invoke();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<VideoJob> SaveVideoJobAsync(VideoSession session, VideoJob job, string errorMessage)
    {
        try { return await Task.Run(() => session.Library.SaveAsync(job)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (CurrentVideoSession(session)) { _videoStorageError = errorMessage; _refreshVideoPage?.Invoke(); }
            return job;
        }
    }

    private void SetVideoTile(VideoTileItem tile)
    {
        for (var i = 0; i < _videoGallery.Count; i++)
            if (_videoGallery[i].Job.Id == tile.Job.Id) { _videoGallery[i] = tile; return; }
        _videoGallery.Insert(_videoGallery.FirstOrDefault()?.Job.Id == Guid.Empty ? 1 : 0, tile);
    }
}
