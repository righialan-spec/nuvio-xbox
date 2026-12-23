using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Nuvio.Diagnostics;
using Windows.Data.Json;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Streaming.Adaptive;
using Windows.UI.Xaml.Controls;
using Windows.Storage.Streams;
using Windows.Web.Http;

namespace Nuvio.Playback
{
    internal sealed class OpenRequest
    {
        public string Id;
        public string Url;
        public double StartSeconds;
        public Dictionary<string, string> Headers = new Dictionary<string, string>();
        public bool HardwareDecoding = true;
        public string EngineMode = "auto";
        public string DecoderMode = "system";
    }

    /// <summary>Native Windows Media Foundation playback for the UWP app.</summary>
    internal sealed class NativeMediaPlayer : IDisposable
    {
        private MediaPlayerElement _view;
        private MediaPlayer _mediaPlayer;
        private MediaSource _source;
        private HttpRangeStream _rangeStream;
        private IRandomAccessStream _randomAccessStream;
        private Windows.Web.Http.HttpClient _adaptiveHttpClient;
        private string _pageId;
        private bool _readySent;
        private bool _openFailed;
        private string _lastErrorKind; // e.g. SourceNotSupported, DecodingError, ManifestDownloadFailure
        private bool _disposed;
        private long _openGeneration;
        private long _lastPositionEventTicks;
        private double _pendingStartSeconds;
        private bool _playWhenOpened;
        private CancellationTokenSource _openCancellation;
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

        public event Action<string, JsonObject> EventRaised;
        public string Version { get; private set; } = "Windows Media Foundation";

        public void Initialize(MediaPlayerElement view)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(NativeMediaPlayer));
            if (_mediaPlayer != null) return;
            if (view == null) throw new ArgumentNullException(nameof(view));
            _view = view;
            CreateMediaPlayer();
        }

        private void CreateMediaPlayer()
        {
            if (_view == null) throw new InvalidOperationException("The native video surface is not available.");
            if (_mediaPlayer != null) return;

            var player = new MediaPlayer { AutoPlay = false, IsMuted = false, Volume = 1.0 };
            // The app is a video player, not a music player: keep Xbox's guide
            // from showing it as a background-audio app. Pausing/playing from
            // the guide stops working after this; control stays in the app.
            try { player.SystemMediaTransportControls.IsEnabled = false; }
            catch (Exception ex) { Log.Write("Disabling system media transport controls failed: " + ex.Message); }
            try { player.CommandManager.IsEnabled = false; }
            catch (Exception ex) { Log.Write("Disabling the media command manager failed: " + ex.Message); }
            player.MediaFailed += OnMediaFailed;
            player.MediaEnded += OnMediaEnded;
            player.MediaOpened += OnMediaOpened;
            player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
            player.PlaybackSession.PositionChanged += OnPositionChanged;
            player.PlaybackSession.NaturalDurationChanged += OnNaturalDurationChanged;
            player.PlaybackSession.NaturalVideoSizeChanged += OnNaturalVideoSizeChanged;
            player.PlaybackSession.BufferingProgressChanged += OnBufferingProgressChanged;
            try
            {
                _view.SetMediaPlayer(player);
                _mediaPlayer = player;
                Log.Write("Native Windows Media Foundation player ready");
            }
            catch
            {
                player.MediaFailed -= OnMediaFailed;
                player.MediaEnded -= OnMediaEnded;
                player.MediaOpened -= OnMediaOpened;
                player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
                player.PlaybackSession.PositionChanged -= OnPositionChanged;
                player.PlaybackSession.NaturalDurationChanged -= OnNaturalDurationChanged;
                player.PlaybackSession.NaturalVideoSizeChanged -= OnNaturalVideoSizeChanged;
                player.PlaybackSession.BufferingProgressChanged -= OnBufferingProgressChanged;
                player.Dispose();
                throw;
            }
        }

        private void SetViewOpacity(double opacity)
        {
            var view = _view;
            if (view == null) return;
            try
            {
                if (view.Dispatcher.HasThreadAccess)
                {
                    view.Opacity = opacity;
                    return;
                }

                var ignored = view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || !ReferenceEquals(_view, view)) return;
                    view.Opacity = opacity;
                });
            }
            catch (Exception ex)
            {
                Log.Error("Updating the native video surface failed", ex);
            }
        }

        public void SetUnavailable(string reason) { RaiseState("error", reason); RaiseEnded("error", reason); }

        public void Open(OpenRequest request)
        {
            CancelPendingOpen();
            var generation = Interlocked.Increment(ref _openGeneration);
            _pageId = request == null ? null : request.Id;
            _readySent = false;
            _openFailed = false;
            _lastErrorKind = null;
            _playWhenOpened = false;
            _pendingStartSeconds = 0;
            if (_view == null)
            {
                FailOpen(generation, "The native media player is not ready.");
                return;
            }

            Uri uri;
            if (request == null || !Uri.TryCreate(request.Url, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                FailOpen(generation, "This player accepts direct HTTP or HTTPS media links.");
                return;
            }
            try
            {
                CreateMediaPlayer();
                _mediaPlayer.Pause();
                ClearCurrentSource();
                if (_view != null) SetViewOpacity(0);
                _openCancellation = new CancellationTokenSource();
                var token = _openCancellation.Token;
                RaiseState("opening", null);

                // These tasks never block the WebView message/UI thread. The source resolver catches
                // every failure itself, while a separate watchdog covers MediaPlayer.Open/Play stalls.
                _ = OpenSourceAsync(request, uri, generation, token);
                _ = WatchOpenTimeoutAsync(generation);
            }
            catch (Exception ex)
            {
                Log.Error("Native media source could not be opened", ex);
                FailOpen(generation, ex.Message);
            }
        }

        private async Task OpenSourceAsync(OpenRequest request, Uri uri, long generation, CancellationToken token)
        {
            MediaSource source = null;
            HttpRangeStream rangeStream = null;
            IRandomAccessStream randomAccessStream = null;
            Windows.Web.Http.HttpClient adaptiveClient = null;
            try
            {
                var hasHeaders = request.Headers != null && request.Headers.Count > 0;
                var path = uri.AbsolutePath.ToLowerInvariant();
                var adaptive = path.EndsWith(".m3u8") || path.EndsWith(".mpd") || path.EndsWith(".m3u");
                if (!adaptive && !HasMediaExtension(path))
                {
                    // Extension-less links (e.g. /redirect) can still be HLS/DASH:
                    // check the served Content-Type before choosing a player path.
                    // A failed probe changes nothing — the link is tried as before.
                    var probedType = await ProbeContentTypeAsync(uri, request.Headers, token);
                    if (IsAdaptiveContentType(probedType))
                    {
                        adaptive = true;
                        Log.Write("Adaptive stream detected by content type: " + probedType);
                    }
                }
                // Diagnostic only: header names, host and path — never header
                // values or the query string, which may carry tokens.
                Log.Write("Opening native media: adaptive=" + adaptive +
                    " headers=" + (hasHeaders ? string.Join(",", request.Headers.Keys) : "none") +
                    " host=" + uri.Host + " path=" + uri.AbsolutePath);
                if (adaptive && !hasHeaders)
                {
                    // MediaSource.CreateFromUri invokes the platform's adaptive URI resolver.
                    // This is the recommended simple path for HLS/DASH when no custom headers
                    // are needed, and avoids false manifest-download failures in explicit parsing.
                    Log.Write("Opening adaptive media through the platform URI resolver");
                    source = MediaSource.CreateFromUri(uri);
                }
                else if (adaptive)
                {
                    AdaptiveMediaSourceCreationResult result;
                    adaptiveClient = CreateAdaptiveClient(request.Headers);
                    result = await AdaptiveMediaSource.CreateFromUriAsync(uri, adaptiveClient).AsTask(token);
                    token.ThrowIfCancellationRequested();
                    if (result.Status != AdaptiveMediaSourceCreationStatus.Success)
                    {
                        var httpStatus = result.HttpResponseMessage == null
                            ? string.Empty
                            : " HTTP " + (int)result.HttpResponseMessage.StatusCode;
                        Log.Write("Adaptive stream creation failed: " + result.Status + httpStatus +
                            (result.HttpResponseMessage == null ? " (no HTTP response)" : string.Empty) +
                            "; falling back to the platform URI resolver");
                        // Explicit parsing can fail where the platform resolver
                        // succeeds (and vice versa): try the other path before
                        // giving up on this source entirely.
                        source = MediaSource.CreateFromUri(uri);
                        adaptiveClient.Dispose();
                        adaptiveClient = null;
                    }
                    else source = MediaSource.CreateFromAdaptiveMediaSource(result.MediaSource);
                }
                else if (hasHeaders)
                {
                    rangeStream = await HttpRangeStream.CreateAsync(uri, request.Headers, token);
                    randomAccessStream = rangeStream.AsRandomAccessStream();
                    source = MediaSource.CreateFromStream(randomAccessStream, rangeStream.ContentType);
                }
                else source = MediaSource.CreateFromUri(uri);

                if (!IsCurrentOpen(generation, token)) return;
                var activePlayer = _mediaPlayer;
                _source = source;
                _rangeStream = rangeStream;
                _randomAccessStream = randomAccessStream;
                _adaptiveHttpClient = adaptiveClient;
                source = null;
                rangeStream = null;
                randomAccessStream = null;
                adaptiveClient = null;
                _pendingStartSeconds = Math.Max(0, request.StartSeconds);
                _playWhenOpened = true;
                activePlayer.Source = _source;
            }
            catch (OperationCanceledException)
            {
                // A replacement request, Stop(), disposal, or the open timeout cancelled this load.
            }
            catch (Exception ex)
            {
                Log.Error("Native media source could not be opened", ex);
                FailOpen(generation, ex.Message);
            }
            finally
            {
                source?.Dispose();
                randomAccessStream?.Dispose();
                rangeStream?.Dispose();
                adaptiveClient?.Dispose();
            }
        }

        private static bool HasMediaExtension(string path)
        {
            return path.EndsWith(".mp4") || path.EndsWith(".m4v") || path.EndsWith(".mkv") ||
                path.EndsWith(".webm") || path.EndsWith(".mov") || path.EndsWith(".ts") ||
                path.EndsWith(".avi") || path.EndsWith(".mp3") || path.EndsWith(".m4a") ||
                path.EndsWith(".m3u8") || path.EndsWith(".mpd") || path.EndsWith(".m3u");
        }

        private static bool IsAdaptiveContentType(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;
            var type = contentType.Trim().ToLowerInvariant();
            return type.StartsWith("application/vnd.apple.mpegurl") ||
                type.StartsWith("application/x-mpegurl") ||
                type.StartsWith("application/dash+xml");
        }

        // Best-effort HEAD probe for extension-less links. Returns the media
        // type or null on any failure; never throws, so a probe problem can
        // never break an otherwise playable link.
        private static async Task<string> ProbeContentTypeAsync(Uri uri, IDictionary<string, string> headers, CancellationToken token)
        {
            try
            {
                using (var client = new Windows.Web.Http.HttpClient())
                {
                    if (headers != null)
                    {
                        var hasUserAgent = false;
                        foreach (var header in headers)
                        {
                            if (string.IsNullOrWhiteSpace(header.Key) ||
                                header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                            if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) hasUserAgent = true;
                            client.DefaultRequestHeaders.TryAppendWithoutValidation(header.Key, header.Value ?? string.Empty);
                        }
                        if (!hasUserAgent) client.DefaultRequestHeaders.TryAppendWithoutValidation("User-Agent", "NuvioUWP");
                    }
                    using (var response = await client.SendRequestAsync(new Windows.Web.Http.HttpRequestMessage(Windows.Web.Http.HttpMethod.Head, uri)).AsTask(token))
                    {
                        return response.IsSuccessStatusCode && response.Content.Headers.ContentType != null
                            ? response.Content.Headers.ContentType.MediaType
                            : null;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Write("Content-type probe failed for host " + uri.Host + " (" + ex.Message + ")");
                return null;
            }
        }

        private static Windows.Web.Http.HttpClient CreateAdaptiveClient(IDictionary<string, string> headers)
        {
            var client = new Windows.Web.Http.HttpClient();
            foreach (var header in headers)
            {
                if (string.IsNullOrWhiteSpace(header.Key) || header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (!client.DefaultRequestHeaders.TryAppendWithoutValidation(header.Key, header.Value ?? string.Empty))
                {
                    client.Dispose();
                    throw new InvalidOperationException("The media request header '" + header.Key + "' cannot be applied to this adaptive stream.");
                }
            }
            return client;
        }

        private async Task WatchOpenTimeoutAsync(long generation)
        {
            try
            {
                await Task.Delay(OpenTimeout).ConfigureAwait(false);
                var view = _view;
                if (view == null || _disposed) return;
                await view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (IsCurrentOpen(generation, CancellationToken.None) && !_readySent && !_openFailed)
                    {
                        FailOpen(generation, "The stream did not start within 30 seconds. Check the link or network, then try again.");
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error("Playback startup watchdog failed", ex);
            }
        }

        private bool IsCurrentOpen(long generation, CancellationToken token)
        {
            return !_disposed && !token.IsCancellationRequested &&
                generation == Interlocked.Read(ref _openGeneration) && !_openFailed;
        }

        private void FailOpen(long generation, string message)
        {
            if (generation != Interlocked.Read(ref _openGeneration) || _disposed || _openFailed) return;
            _openFailed = true;
            if (_lastErrorKind == null && !string.IsNullOrEmpty(message) && message.Contains("ManifestDownloadFailure"))
                _lastErrorKind = "ManifestDownloadFailure";
            _playWhenOpened = false;
            CancelPendingOpen();
            try
            {
                if (_mediaPlayer != null) _mediaPlayer.Pause();
            }
            catch (Exception ex) { Log.Error("Clearing failed native media source failed", ex); }
            if (_view != null) SetViewOpacity(0);
            ClearCurrentSource();
            RaiseState("error", message);
            RaiseEnded("error", message);
        }

        private void CancelPendingOpen()
        {
            var cancellation = _openCancellation;
            _openCancellation = null;
            if (cancellation == null) return;
            try { cancellation.Cancel(); }
            catch (Exception ex) { Log.Error("Cancelling pending media open failed", ex); }
            cancellation.Dispose();
        }

        private void ClearCurrentSource()
        {
            try { if (_mediaPlayer != null) _mediaPlayer.Source = null; }
            catch (Exception ex) { Log.Error("Clearing native media source failed", ex); }
            DisposeCurrentSourceResources();
        }

        private void DisposeCurrentSourceResources()
        {
            try { _source?.Dispose(); } catch (Exception ex) { Log.Error("Closing media source failed", ex); }
            try { _randomAccessStream?.Dispose(); } catch (Exception ex) { Log.Error("Closing media stream failed", ex); }
            try { _rangeStream?.Dispose(); } catch (Exception ex) { Log.Error("Closing HTTP range stream failed", ex); }
            try { _adaptiveHttpClient?.Dispose(); } catch (Exception ex) { Log.Error("Closing adaptive HTTP client failed", ex); }
            _source = null;
            _randomAccessStream = null;
            _rangeStream = null;
            _adaptiveHttpClient = null;
        }

        public void Stop()
        {
            Interlocked.Increment(ref _openGeneration);
            CancelPendingOpen();
            _openFailed = true;
            _playWhenOpened = false;
            if (_view != null) SetViewOpacity(0);
            ReleaseMediaPlayer();
            RaiseState("stopped", null);
        }

        public void SetPaused(bool paused) { if (_mediaPlayer != null) { if (paused) _mediaPlayer.Pause(); else _mediaPlayer.Play(); } }
        public void TogglePause()
        {
            if (_mediaPlayer == null) return;
            if (_mediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) _mediaPlayer.Pause();
            else _mediaPlayer.Play();
        }
        public void Seek(double seconds)
        {
            if (_mediaPlayer == null || seconds < 0) return;
            try { _mediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(seconds); }
            catch (Exception ex) { Log.Error("Seeking native playback failed", ex); }
        }
        public void SetVolume(int volume) { if (_mediaPlayer != null) _mediaPlayer.Volume = Math.Max(0, Math.Min(100, volume)) / 100.0; }
        public void SetMute(bool muted) { if (_mediaPlayer != null) _mediaPlayer.IsMuted = muted; }
        public void SetRate(double rate)
        {
            if (_mediaPlayer == null || rate <= 0) return;
            try { _mediaPlayer.PlaybackSession.PlaybackRate = Math.Max(0.25, Math.Min(4.0, rate)); }
            catch (Exception ex) { Log.Error("Setting playback rate failed", ex); }
        }

        // These controls remain harmless: arbitrary remote MediaSource URLs do not expose reliable
        // per-track selection or synchronization controls through the UWP MediaPlayerElement API.
        public void SetAudioTrack(int trackId) { }
        public void SetSubtitleTrack(int trackId) { }
        public void SetSubtitleDelay(long milliseconds) { }
        public void SetAudioDelay(long milliseconds) { }
        public void SetAspect(string mode)
        {
            if (_view != null) _view.Stretch = string.Equals(mode, "fill", StringComparison.OrdinalIgnoreCase)
                ? Windows.UI.Xaml.Media.Stretch.Fill : Windows.UI.Xaml.Media.Stretch.Uniform;
        }
        public void SetViewSize(double width, double height) { }

        private void ReleaseMediaPlayer()
        {
            var player = _mediaPlayer;
            if (player == null)
            {
                ClearCurrentSource();
                return;
            }

            try { player.Pause(); }
            catch (Exception ex) { Log.Error("Pausing native playback for cleanup failed", ex); }

            // Detach the source and rendering surface before disposing the source/player. Keeping
            // the surface bound to a stopped player can retain decoder/GPU resources after exit.
            try { player.Source = null; }
            catch (Exception ex) { Log.Error("Clearing native media source for cleanup failed", ex); }
            try { if (_view != null) _view.SetMediaPlayer(null); }
            catch (Exception ex) { Log.Error("Detaching the native media surface failed", ex); }
            DisposeCurrentSourceResources();

            player.MediaFailed -= OnMediaFailed;
            player.MediaEnded -= OnMediaEnded;
            player.MediaOpened -= OnMediaOpened;
            player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
            player.PlaybackSession.PositionChanged -= OnPositionChanged;
            player.PlaybackSession.NaturalDurationChanged -= OnNaturalDurationChanged;
            player.PlaybackSession.NaturalVideoSizeChanged -= OnNaturalVideoSizeChanged;
            player.PlaybackSession.BufferingProgressChanged -= OnBufferingProgressChanged;
            try { player.Dispose(); }
            catch (Exception ex) { Log.Error("Disposing native playback failed", ex); }
            _mediaPlayer = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _openGeneration);
            CancelPendingOpen();
            ReleaseMediaPlayer();
            _view = null;
        }

        private void OnMediaOpened(MediaPlayer sender, object args)
        {
            if (_disposed || _openFailed || !_playWhenOpened || !ReferenceEquals(sender, _mediaPlayer)) return;
            _playWhenOpened = false;
            try
            {
                if (_pendingStartSeconds > 0)
                    sender.PlaybackSession.Position = TimeSpan.FromSeconds(_pendingStartSeconds);
                sender.Play();
                Log.Write("Media source opened; starting playback");
            }
            catch (Exception ex)
            {
                Log.Error("Starting opened media failed", ex);
                FailOpen(Interlocked.Read(ref _openGeneration), ex.Message);
            }
        }

        private void OnNaturalVideoSizeChanged(MediaPlaybackSession sender, object args)
        {
            SignalVideoReady(sender);
        }

        private void SignalVideoReady(MediaPlaybackSession session)
        {
            if (_disposed || _openFailed || _readySent ||
                session.PlaybackState != MediaPlaybackState.Playing ||
                session.NaturalVideoHeight == 0 || session.NaturalVideoWidth == 0)
                return;

            _readySent = true;
            CancelPendingOpen();
            Log.Write("Native video track ready (" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + ")");
            Raise("player.ready", new JsonObject());
            if (_view != null) SetViewOpacity(1);
        }

        private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            // Playback callbacks may arrive after Stop() or on a media worker thread.
            if (_disposed || _openFailed) return;
            if (sender.PlaybackState == MediaPlaybackState.Playing)
            {
                SignalVideoReady(sender);
                RaiseState("playing", null);
                // WMF BufferingProgress rarely reaches 100% while streaming,
                // so tell the page buffering is complete once we are playing.
                var bufferingPayload = new JsonObject();
                bufferingPayload.SetNamedValue("percent", JsonValue.CreateNumberValue(100));
                Raise("player.buffering", bufferingPayload);
            }
            else if (sender.PlaybackState == MediaPlaybackState.Buffering) RaiseState("buffering", null);
            else if (sender.PlaybackState == MediaPlaybackState.Paused) RaiseState("paused", null);
            else RaiseState("stopped", null);
        }
        private void OnPositionChanged(MediaPlaybackSession sender, object args)
        {
            // PositionChanged can fire several times per second. Coalesce progress updates so
            // the WebView bridge doesn't build a backlog on the Xbox renderer thread.
            var now = DateTime.UtcNow.Ticks;
            var previous = Interlocked.Read(ref _lastPositionEventTicks);
            if (now - previous < TimeSpan.TicksPerMillisecond * 250 ||
                Interlocked.CompareExchange(ref _lastPositionEventTicks, now, previous) != previous)
                return;

            var payload = new JsonObject();
            payload.SetNamedValue("time", JsonValue.CreateNumberValue(Math.Max(0, sender.Position.TotalSeconds)));
            payload.SetNamedValue("duration", JsonValue.CreateNumberValue(Math.Max(0, sender.NaturalDuration.TotalSeconds)));
            Raise("player.time", payload);
        }
        private void OnNaturalDurationChanged(MediaPlaybackSession sender, object args)
        {
            if (sender.NaturalDuration.TotalSeconds <= 0) return;
            var payload = new JsonObject();
            payload.SetNamedValue("duration", JsonValue.CreateNumberValue(sender.NaturalDuration.TotalSeconds));
            Raise("player.duration", payload);
        }
        private void OnBufferingProgressChanged(MediaPlaybackSession sender, object args)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("percent", JsonValue.CreateNumberValue(Math.Max(0, Math.Min(100, sender.BufferingProgress * 100))));
            Raise("player.buffering", payload);
        }
        private void OnMediaEnded(MediaPlayer sender, object args)
        {
            _playWhenOpened = false;
            if (_view != null) SetViewOpacity(0);
            ClearCurrentSource();
            RaiseEnded("eof", null);
        }
        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            var message = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "Windows Media Foundation could not play this media." : args.ErrorMessage;
            _lastErrorKind = args.Error.ToString();
            Log.Write("Native playback failed (" + args.Error + "): " + message);
            if (_openFailed || _disposed) return;
            _openFailed = true;
            _playWhenOpened = false;
            CancelPendingOpen();
            if (_view != null) SetViewOpacity(0);
            ClearCurrentSource();
            RaiseState("error", message);
            RaiseEnded("error", message);
        }
        private void RaiseState(string state, string message)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("state", JsonValue.CreateStringValue(state));
            if (message != null) payload.SetNamedValue("message", JsonValue.CreateStringValue(message));
            Raise("player.state", payload);
        }
        private void RaiseEnded(string reason, string message)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("reason", JsonValue.CreateStringValue(reason));
            if (message != null) payload.SetNamedValue("message", JsonValue.CreateStringValue(message));
            // Lets the hybrid player tell codec failures (which VLC can play)
            // apart from other errors. Never carries header values or URLs.
            if (reason == "error" && !string.IsNullOrEmpty(_lastErrorKind))
                payload.SetNamedValue("errorKind", JsonValue.CreateStringValue(_lastErrorKind));
            Raise("player.ended", payload);
        }
        private void Raise(string type, JsonObject payload)
        {
            payload.SetNamedValue("id", _pageId == null ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(_pageId));
            EventRaised?.Invoke(type, payload);
        }
    }
}
