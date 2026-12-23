using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FFmpegInteropX;
using Nuvio.Core;
using Nuvio.Diagnostics;
using Windows.Data.Json;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Xaml.Controls;

namespace Nuvio.Playback
{
    /// <summary>
    /// Primary playback engine: FFmpegInteropX decodes the stream (including the
    /// containers and codecs Windows Media Foundation rejects, such as MKV/HEVC/
    /// AV1/DTS) and hands the result to a plain UWP MediaPlayer, so it plays on
    /// the same MediaPlayerElement surface WMF used — no second video view.
    /// Hardware decoding is D3D11 through VideoDecoderMode.Automatic.
    ///
    /// Sources that need request headers (Origin/User-Agent/Referer) are fed
    /// through the seekable HttpRangeStream, which sends the headers itself;
    /// everything else is opened by FFmpeg from the URI, with reconnect options
    /// so dropped connections are picked back up. HLS/DASH playlists are also
    /// opened from the URI, because FFmpeg has to fetch the segments itself.
    /// </summary>
    internal sealed class FfmpegPlayer : IDisposable
    {
        private const string DefaultUserAgent = "NuvioUWP";
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(30);

        private MediaPlayerElement _view;
        private MediaPlayer _mediaPlayer;
        private FFmpegMediaSource _ffmpegSource;
        private MediaPlaybackItem _playbackItem;
        private HttpRangeStream _rangeStream;
        private IRandomAccessStream _randomAccessStream;
        private string _pageId;
        private bool _readySent;
        private bool _openFailed;
        private string _lastErrorKind; // e.g. DecodingError, SourceNotSupported, NetworkError
        // HTTP status parsed from the open exception chain, when the
        // failing layer named one (0 = not visible on this path, e.g.
        // FFmpeg fetching the URI itself). Feeds the recovery class;
        // the status integer is the only part of the message kept.
        private int _lastHttpStatus;
        private bool _disposed;
        private long _openGeneration;
        // 6.1b: generation whose 416 retry already ran (-1 when none). A
        // retry reopens the same source from byte 0 inside the same
        // generation, so the guard is per generation, not per open.
        private long _retriedFromZero416Generation = -1;
        private long _lastPositionEventTicks;
        // Buffering-progress coalescing (stutter audit finding 10):
        // BufferingProgressChanged had no dedup or throttle, so every
        // raw event allocated a payload and hopped to the UI thread for
        // an int percent the page mostly does not display. Events are
        // deduped to that int percent (PlayerService rounds the payload
        // to int anyway, so the page-visible value is unchanged) and
        // throttled to 250ms, latest value wins in
        // _pendingBufferingPercent. The pending value is flushed on
        // every state transition and on BufferingEnded, and the 0/100
        // edges and jumps of 10+ points always send immediately, so
        // buffering-complete is never dropped. The lock is only held
        // for the field checks, never while raising.
        private readonly object _bufferingGateLock = new object();
        private int _lastBufferingPercentSent = -1;
        private int _pendingBufferingPercent = -1;
        private long _lastBufferingSentTicks;
        private long _lastHeartbeatTicks;
        private long _positionChangedSinceHeartbeat;
        private long _lastPositionChangedTicks;
        private double _lastPositionSeconds;
        private bool _hardwareDecodingRequested;
        private double _pendingStartSeconds;
        private bool _playWhenOpened;
        private CancellationTokenSource _openCancellation;
        private long _confirmedGeneration;
        private long _playbackConfirmedTicks;
        private double _confirmedPositionSeconds;
        private int _videoSizeSeekDone;
        private bool _videoSizeWasZero;
        // Set by OnNaturalVideoSizeChanged, reset per open: the closest
        // managed signal to "a first frame arrived" for this open. No
        // frame-server API is used — enabling IsVideoFrameServerEnabled
        // would change rendering.
        private bool _naturalVideoSizeSeen;
        private int _pausedKickDone;
        private double _pausedKickPositionSeconds;
        private int _pausedKickElapsedSeconds;
        private long _mediaPlayerCreated;
        private long _heartbeatCount;
        private double _rateBaselinePositionSeconds;
        private long _rateBaselineTicks;
        private bool _rateBaselineValid;
        private int _slowHeartbeatStreak;
        private bool _slowRateLogged;
        private int _slowKickDone;
        private bool _slowKickOutcomePending;
        private Windows.UI.Xaml.DispatcherTimer _heartbeatTimer;
        private long _positionChangedSinceTimerHeartbeat;
        private double _timerRateBaselinePositionSeconds;
        private long _timerRateBaselineTicks;
        private bool _timerRateBaselineValid;
        private double _surfaceOpacity;

        public event Action<string, JsonObject> EventRaised;
        public string Version { get; private set; } = "FFmpegInteropX";

        public void Initialize(MediaPlayerElement view)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(FfmpegPlayer));
            if (_mediaPlayer != null) return;
            if (view == null) throw new ArgumentNullException(nameof(view));
            _view = view;
            CreateMediaPlayer();
            StartHeartbeatTimer();
        }

        private void CreateMediaPlayer()
        {
            if (_view == null) throw new InvalidOperationException("The media surface is not available.");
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
            player.PlaybackSession.BufferingStarted += OnBufferingStarted;
            player.PlaybackSession.BufferingEnded += OnBufferingEnded;
            try
            {
                _view.SetMediaPlayer(player);
                _mediaPlayer = player;
                Interlocked.Increment(ref _mediaPlayerCreated);
                Log.Write("FFmpegInteropX player ready");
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
                player.PlaybackSession.BufferingStarted -= OnBufferingStarted;
                player.PlaybackSession.BufferingEnded -= OnBufferingEnded;
                player.Dispose();
                throw;
            }
        }

        // F3: timer-driven heartbeat. The event-driven heartbeat in
        // OnPositionChanged goes silent if PositionChanged stops firing
        // at all, which is exactly the freeze the log then cannot
        // explain. DispatcherTimer ticks on the UI thread at a fixed
        // interval (Microsoft Learn, Windows.UI.Xaml.DispatcherTimer:
        // Tick fires after Interval elapses and keeps firing until
        // Stop; available since 10.0.10240.0), so the tick reads
        // session.Position directly instead of waiting for an event.
        // Started once with the player, stopped only on Dispose; the
        // tick itself is a no-op outside confirmed playback, so the
        // open watchdog stays the only voice before confirmation.
        // Note: the timer also stops while the app is suspended — a
        // suspended app is not playing, so no heartbeat is lost there.
        private void StartHeartbeatTimer()
        {
            if (_heartbeatTimer != null) return;
            try
            {
                var timer = new Windows.UI.Xaml.DispatcherTimer();
                timer.Interval = TimeSpan.FromSeconds(10);
                timer.Tick += OnHeartbeatTimerTick;
                _heartbeatTimer = timer;
                timer.Start();
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg timer heartbeat could not start: " + ex.GetType().Name);
            }
        }

        private void StopHeartbeatTimer()
        {
            var timer = _heartbeatTimer;
            _heartbeatTimer = null;
            if (timer == null) return;
            try
            {
                timer.Stop();
                timer.Tick -= OnHeartbeatTimerTick;
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg timer heartbeat could not stop: " + ex.GetType().Name);
            }
        }

        private void SetViewOpacity(double opacity)
        {
            var view = _view;
            if (view == null) return;
            // F15: track the intended opacity synchronously. The old
            // code set _surfaceOpacity only inside the dispatcher
            // callback, so MemorySnapshot read from heartbeat/open
            // threads saw the previous value (surface=0 in the same
            // second the video became ready).
            _surfaceOpacity = opacity;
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
                Log.Error("Updating the media surface failed", ex);
            }
        }

        public void SetUnavailable(string reason)
        {
            _lastErrorKind = "Unavailable";
            _lastHttpStatus = 0;
            RaiseState("error", reason);
            RaiseEnded("error", reason);
        }

        public void Open(OpenRequest request)
        {
            CancelPendingOpen();
            var generation = Interlocked.Increment(ref _openGeneration);
            _pageId = request == null ? null : request.Id;
            _readySent = false;
            _openFailed = false;
            _lastErrorKind = null;
            _lastHttpStatus = 0;
            _hardwareDecodingRequested = request != null && request.HardwareDecoding;
            _lastPositionSeconds = request == null ? 0 : Math.Max(0, request.StartSeconds);
            _playWhenOpened = false;
            _pendingStartSeconds = 0;
            _playbackConfirmedTicks = 0;
            _confirmedPositionSeconds = 0;
            _videoSizeSeekDone = 0;
            _videoSizeWasZero = false;
            _naturalVideoSizeSeen = false;
            _confirmedGeneration = 0;
            _pausedKickDone = 0;
            _pausedKickPositionSeconds = 0;
            _pausedKickElapsedSeconds = 0;
            _slowKickDone = 0;
            _slowKickOutcomePending = false;
            ResetBufferingGate();
            InvalidateRateBaseline();
            if (_view == null)
            {
                FailOpen(generation, "The media player is not ready.", "PlayerNotReady");
                return;
            }

            Uri uri;
            if (request == null || !Uri.TryCreate(request.Url, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                FailOpen(generation, "This player accepts direct HTTP or HTTPS media links.", "InvalidSource");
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
                Log.Write(MemorySnapshot());

                // These tasks never block the WebView message/UI thread. The source resolver catches
                // every failure itself, while a separate watchdog covers MediaPlayer.Open/Play stalls.
                _ = OpenSourceAsync(request, uri, generation, token);
                _ = WatchOpenTimeoutAsync(generation);
            }
            catch (Exception ex)
            {
                // Messages are included URL-redacted (see DescribeOpenException):
                // the message may carry the stream URL, so it is never logged raw.
                Log.Write("FFmpeg media source could not be opened: " + DescribeOpenException(ex) +
                    " hwdec=" + _hardwareDecodingRequested + " at " + Math.Round(_lastPositionSeconds) + "s");
                FailOpen(generation, "FFmpeg could not open this source.", ClassifyOpenError(ex), TryParseHttpStatus(ex));
            }
        }

        // Log-safe path shape: a whitelisted first segment (the route
        // kind — /play/, /direct/) plus the file extension when one is
        // present. Every other segment may carry a token and is never
        // logged; an unknown route logs as /... .
        private static string PathShape(Uri uri)
        {
            var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var shape = "/...";
            if (segments.Length > 0)
            {
                var first = segments[0].ToLowerInvariant();
                if (first == "play" || first == "direct" || first == "stream" ||
                    first == "video" || first == "movie" || first == "download" ||
                    first == "api" || first == "hls" || first == "dash")
                {
                    shape = "/" + first + "/...";
                }
            }
            if (segments.Length > 0)
            {
                var last = segments[segments.Length - 1];
                var dot = last.LastIndexOf('.');
                if (dot > 0 && dot < last.Length - 1 && last.Length - dot <= 6)
                {
                    var ext = last.Substring(dot).ToLowerInvariant();
                    var safe = true;
                    foreach (var c in ext)
                    {
                        if (!char.IsLetterOrDigit(c) && c != '.') { safe = false; break; }
                    }
                    if (safe) shape += " ext=" + ext;
                }
            }
            return shape;
        }

        private async Task OpenSourceAsync(OpenRequest request, Uri uri, long generation, CancellationToken token)
        {
            FFmpegMediaSource ffmpegSource = null;
            HttpRangeStream rangeStream = null;
            IRandomAccessStream randomAccessStream = null;
            // Which open stage failed: "connect" is our own HTTP stack
            // (HttpRangeStream), "probe" is FFmpeg reading the container
            // from that stream, "fetch+probe" is FFmpeg fetching the URI
            // itself (adaptive playlists and header-less sources).
            var stage = "connect";
            try
            {
                var hasHeaders = request.Headers != null && request.Headers.Count > 0;
                var adaptive = StreamAnalysis.IsAdaptiveUrl(uri.AbsoluteUri);
                // Diagnostic only: header names, host and path shape —
                // never header values, the query string, or path
                // segments, which may carry tokens.
                Log.Write("Opening FFmpeg media: adaptive=" + adaptive +
                    " headers=" + (hasHeaders ? string.Join(",", request.Headers.Keys) : "none") +
                    " host=" + uri.Host + " path=" + PathShape(uri));
                // Requested decoder only: FFmpegInteropX reports the ACTUAL
                // decoder (VideoStreamInfo.DecoderEngine) once playback has
                // started — see LogActualDecoder, called when the video is
                // ready and on failure. Automatic asks for D3D11 hardware
                // and falls back to software if it is unavailable.
                Log.Write("FFmpeg decoder: " + RequestedDecoderLabel(request.HardwareDecoding, request.DecoderMode));

                var config = CreateConfig(request);
                if (hasHeaders && !adaptive)
                {
                    // The headers ride on our own HTTP stack (HttpRangeStream),
                    // which also gives FFmpeg a seekable stream. FFmpeg itself
                    // never sees the header values.
                    Log.Write("FFmpeg open stage: connect (HttpRangeStream, host=" + uri.Host + ")");
                    rangeStream = await HttpRangeStream.CreateAsync(uri, request.Headers, token);
                    randomAccessStream = rangeStream.AsRandomAccessStream();
                    stage = "probe";
                    Log.Write("FFmpeg open stage: probe (CreateFromStream)");
                    ffmpegSource = await FFmpegMediaSource.CreateFromStreamAsync(randomAccessStream, config).AsTask(token);
                }
                else
                {
                    // FFmpeg fetches the media itself: direct files, and HLS/DASH
                    // playlists whose segments only FFmpeg can resolve. Headers
                    // are passed through FFmpeg's own HTTP options (names only
                    // are ever logged).
                    if (hasHeaders) AddHeaderOptions(config, request.Headers);
                    stage = "fetch+probe";
                    Log.Write("FFmpeg open stage: fetch+probe (CreateFromUri, host=" + uri.Host + ")");
                    ffmpegSource = await FFmpegMediaSource.CreateFromUriAsync(uri.AbsoluteUri, config).AsTask(token);
                }
                token.ThrowIfCancellationRequested();

                if (!IsCurrentOpen(generation, token)) return;
                var activePlayer = _mediaPlayer;
                _ffmpegSource = ffmpegSource;
                _playbackItem = ffmpegSource.CreateMediaPlaybackItem();
                _rangeStream = rangeStream;
                _randomAccessStream = randomAccessStream;
                ffmpegSource = null;
                rangeStream = null;
                randomAccessStream = null;
                _pendingStartSeconds = Math.Max(0, request.StartSeconds);
                _playWhenOpened = true;
                Log.Write("Playing with FFmpegInteropX (host " + uri.Host + ")");
                activePlayer.Source = _playbackItem;
            }
            catch (OperationCanceledException)
            {
                // A replacement request, Stop(), disposal, or the open timeout cancelled this load.
            }
            catch (Exception ex)
            {
                // 6.1b: a 416 means the requested start is past the server's
                // end of the file (stale length, or a resume past the end).
                // Reopen the same source from byte 0 once, inside this
                // generation and with the same token — never through Open(),
                // which would raise the generation, cancel this token and
                // forget the retry ever happened. Only the first 416 per
                // generation retries; the stream throws only its first 416
                // anyway, and the guard below covers a wrapped repeat.
                HttpRangeNotSatisfiableException rangeError;
                if (TryFindRangeNotSatisfiable(ex, out rangeError) &&
                    generation != _retriedFromZero416Generation && IsCurrentOpen(generation, token))
                {
                    _retriedFromZero416Generation = generation;
                    Log.Write("FFmpeg source returned HTTP 416; reopening the same source from byte 0 once (attempt 2/2, host=" + uri.Host + ")");
                    var retryRequest = new OpenRequest
                    {
                        Id = request.Id,
                        Url = request.Url,
                        StartSeconds = 0,
                        Headers = request.Headers,
                        HardwareDecoding = request.HardwareDecoding,
                        EngineMode = request.EngineMode,
                        DecoderMode = request.DecoderMode,
                    };
                    await OpenSourceAsync(retryRequest, uri, generation, token);
                    return;
                }
                // Messages are included URL-redacted (see DescribeOpenException).
                // The hwdec flag matters here: a failure while hardware decoding
                // was requested may be a D3D11VA failure, not a bad source.
                Log.Write("FFmpeg media source could not be opened: " + DescribeOpenException(ex) +
                    " stage=" + stage +
                    " hwdec=" + _hardwareDecodingRequested + " at " + Math.Round(_lastPositionSeconds) + "s");
                FailOpen(generation, "FFmpeg could not open this source.", ClassifyOpenError(ex), TryParseHttpStatus(ex));
            }
            finally
            {
                // FFmpegMediaSource may not implement IClosable; release it
                // through IDisposable only if it does.
                (ffmpegSource as IDisposable)?.Dispose();
                randomAccessStream?.Dispose();
                rangeStream?.Dispose();
            }
        }

        // Reconnect on dropped connections, a read-ahead buffer so short stalls
        // do not stop playback, and D3D11 hardware decoding unless the page
        // asked for software decoding.
        private static MediaSourceConfig CreateConfig(OpenRequest request)
        {
            var config = new MediaSourceConfig();
            var options = config.FFmpegOptions;
            options["reconnect"] = "1";
            options["reconnect_streamed"] = "1";
            options["reconnect_on_network_error"] = "1";
            options["timeout"] = "10000000";
            options["stimeout"] = "10000000";
            // Always identify ourselves: without this, header-less
            // opens go out with FFmpeg's Lavf default user agent,
            // which some resolvers tarpit. A caller-supplied
            // User-Agent header wins over the default. (FFmpeg HTTP
            // protocol option name: user_agent.)
            var userAgent = DefaultUserAgent;
            if (request != null && request.Headers != null)
            {
                foreach (var header in request.Headers)
                {
                    if (header.Key != null &&
                        header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(header.Value))
                    {
                        userAgent = header.Value;
                        break;
                    }
                }
            }
            options["user_agent"] = userAgent;
            config.General.ReadAheadBufferEnabled = true;
            config.General.ReadAheadBufferDuration = TimeSpan.FromSeconds(30);
            config.General.ReadAheadBufferSize = 100 * 1024 * 1024;
            Log.Write("FFmpeg read-ahead buffer configured: duration=30s size=100MB (104857600 bytes)");
            config.Video.VideoDecoderMode = SelectVideoDecoderMode(request);
            return config;
        }

        private static VideoDecoderMode SelectVideoDecoderMode(OpenRequest request)
        {
            if (request == null || !request.HardwareDecoding)
                return VideoDecoderMode.ForceFFmpegSoftwareDecoder;
            switch (request.DecoderMode)
            {
                case "d3d11":
                    return VideoDecoderMode.Automatic;
                case "software":
                    return VideoDecoderMode.ForceFFmpegSoftwareDecoder;
                default:
                    return VideoDecoderMode.ForceSystemDecoder;
            }
        }

        // FFmpeg's HTTP protocol reads these options when it opens the URI
        // itself (and its segments). Values are never logged.
        private static void AddHeaderOptions(MediaSourceConfig config, IDictionary<string, string> headers)
        {
            var lines = new List<string>();
            var hasUserAgent = false;
            foreach (var header in headers)
            {
                if (string.IsNullOrWhiteSpace(header.Key) ||
                    header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) hasUserAgent = true;
                lines.Add(header.Key + ": " + (header.Value ?? string.Empty));
            }
            if (!hasUserAgent) lines.Add("User-Agent: " + DefaultUserAgent);
            config.FFmpegOptions["headers"] = string.Join("\r\n", lines) + "\r\n";
        }

        // The 30-second open timeout is unchanged; the watchdog now also
        // logs progress every 5 seconds while the open is still waiting,
        // so a stalled open leaves a trail of session states instead of
        // silence followed by a single OpenTimeout line. It also confirms
        // the open from playback itself: a tick whose state is Playing
        // with a position past the previous tick proves the stream is
        // advancing, even when the video-size gate in SignalVideoReady
        // never fired — so a playing stream is no longer killed at 30s.
        private async Task WatchOpenTimeoutAsync(long generation)
        {
            try
            {
                // Baseline for the playback confirmation: the requested
                // start position (Open reset _lastPositionSeconds to it
                // before launching this task, and this body runs
                // synchronously up to the first await). A first tick past
                // it already proves advancement; later ticks compare
                // against the previous tick instead.
                var previousPositionSeconds = _lastPositionSeconds;
                for (var elapsed = 5; elapsed <= (int)OpenTimeout.TotalSeconds; elapsed += 5)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    if (_disposed || !IsCurrentOpen(generation, CancellationToken.None) || _readySent || _openFailed) return;
                    var tickElapsed = elapsed;
                    var view = _view;
                    if (view == null) return;
                    await view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                    {
                        if (!IsCurrentOpen(generation, CancellationToken.None) || _readySent || _openFailed) return;
                        var session = _mediaPlayer == null ? null : _mediaPlayer.PlaybackSession;
                        if (session != null)
                        {
                            var positionSeconds = session.Position.TotalSeconds;
                            // Round A item 5: playback confirmed but
                            // the ready gate is held at 0x0. The 30s
                            // size guard owns the outcome from here —
                            // the open watchdog must not fail this as
                            // OpenTimeout, nor kick a user pause.
                            if (_playbackConfirmedTicks != 0 && !_readySent)
                            {
                                if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
                                    SignalVideoReady(session);
                                else
                                    Log.Write("FFmpeg ready gate still held (" + tickElapsed + "s, size=0x0 pos=" + Math.Round(positionSeconds) + "s)");
                                previousPositionSeconds = positionSeconds;
                                return;
                            }
                            if (session.PlaybackState == MediaPlaybackState.Playing &&
                                positionSeconds > previousPositionSeconds)
                            {
                                ConfirmOpenByPlayback(generation, session);
                                return;
                            }
                            // A4/F4: frozen at the start — Paused with
                            // barely any movement gets one Play() retry;
                            // still Paused with barely any movement 10s
                            // after the kick fails the open early instead
                            // of waiting for the 30s timeout. The kick
                            // fires on the first tick at or after 10s
                            // that qualifies (not only the 10s tick), and
                            // "barely any" is under 0.5s of advance in
                            // the 5s tick window (not zero movement
                            // only). F5: DownloadProgress is no longer a
                            // condition — for a MediaStreamSource it
                            // reads 100% even while frozen, so it proved
                            // nothing; it stays in the log line as
                            // context only. _playWhenOpened is never raised
                            // here (OnMediaOpened consumed it); the kick goes
                            // straight to the player, as SetPaused does.
                            if (tickElapsed >= 10 && session.PlaybackState == MediaPlaybackState.Paused &&
                                positionSeconds - previousPositionSeconds < 0.5 &&
                                Interlocked.Exchange(ref _pausedKickDone, 1) == 0)
                            {
                                _pausedKickPositionSeconds = positionSeconds;
                                _pausedKickElapsedSeconds = tickElapsed;
                                try
                                {
                                    var player = _mediaPlayer;
                                    if (player != null) player.Play();
                                }
                                catch (Exception ex) { Log.Error("Retrying paused FFmpeg playback failed", ex); }
                                Log.Write("FFmpeg frozen at start (state=Paused pos=" + positionSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s download=" + Math.Round(session.DownloadProgress * 100) + "% at " + tickElapsed + "s); retrying Play() once");
                            }
                            if (_pausedKickDone == 1 && tickElapsed - _pausedKickElapsedSeconds >= 10 && session.PlaybackState == MediaPlaybackState.Paused &&
                                positionSeconds - _pausedKickPositionSeconds < 0.5)
                            {
                                Log.Write("FFmpeg still paused at start after Play() retry (pos=" + positionSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s download=" + Math.Round(session.DownloadProgress * 100) + "% at " + tickElapsed + "s); failing open early");
                                FailOpen(generation, "The stream stayed paused at the start after a playback retry.", "OpenTimeout");
                                return;
                            }
                            previousPositionSeconds = positionSeconds;
                        }
                        // A1: re-check the video size on every watchdog tick while
                        // Playing — the 10s heartbeat is gated on _readySent, so
                        // before confirmation this is the only periodic size
                        // check. Gated on a non-zero size so the readiness-check
                        // diagnostic does not repeat every 5s while the size is 0.
                        if (session != null && session.PlaybackState == MediaPlaybackState.Playing &&
                            session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
                        {
                            SignalVideoReady(session);
                            if (_readySent) return;
                        }
                        if (tickElapsed < (int)OpenTimeout.TotalSeconds) LogOpenProgress(tickElapsed);
                        else FailOpen(generation, "The stream did not start within 30 seconds. Check the link or network, then try again.", "OpenTimeout");
                    });
                }
                // The loop only fails the open when the timeout lands exactly
                // on a 5-second tick (30s today). If OpenTimeout ever stops
                // being a multiple of 5, the loop ends after the last progress
                // tick without failing the open — so wait out the remainder
                // and fail it here, with the same exit guards. At 30s this is
                // a no-op: the 30s tick already called FailOpen, and its
                // _openFailed guard makes the check below return. FailOpen is
                // already called from background threads elsewhere in this
                // file (OpenSourceAsync), so no dispatcher hop is needed here.
                var timeoutSeconds = (int)OpenTimeout.TotalSeconds;
                var remainderSeconds = timeoutSeconds - (timeoutSeconds / 5) * 5;
                if (remainderSeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(remainderSeconds)).ConfigureAwait(false);
                if (_disposed || !IsCurrentOpen(generation, CancellationToken.None) || _readySent || _openFailed ||
                    _playbackConfirmedTicks != 0) return;
                FailOpen(generation, "The stream did not start within 30 seconds. Check the link or network, then try again.", "OpenTimeout");
            }
            catch (Exception ex)
            {
                Log.Error("Playback startup watchdog failed", ex);
            }
        }

        // Runs on the UI thread (from the watchdog): session state,
        // buffering and download progress while the open is still waiting.
        // Guarded: every read here is a COM call on the session, and in
        // log 35 the player was torn down mid-watchdog twice — once as
        // InvalidCastException, once as Shutdown 0xC00D3E85 — both
        // thrown from inside this method. Uncaught, the exception
        // escapes the dispatcher lambda and kills the whole watchdog
        // (its catch is outside the tick loop), so a stuck open never
        // reaches its 30s OpenTimeout failure. The guard logs the torn
        // session instead and lets the watchdog tick on; the next tick
        // exits cleanly once the generation moved or the player is gone.
        // Diagnostic only; a torn session has no progress to report.
        private void LogOpenProgress(int elapsedSeconds)
        {
            try
            {
                var session = _mediaPlayer == null ? null : _mediaPlayer.PlaybackSession;
                if (session == null)
                {
                    Log.Write("FFmpeg open still waiting (" + elapsedSeconds + "s/" + (int)OpenTimeout.TotalSeconds + "s, no playback session)");
                    return;
                }
                Log.Write("FFmpeg open still waiting (" + elapsedSeconds + "s/" + (int)OpenTimeout.TotalSeconds + "s, state=" + session.PlaybackState +
                    " size=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight +
                    " pos=" + Math.Round(session.Position.TotalSeconds) + "s" +
                    " buffering=" + Math.Round(session.BufferingProgress * 100) + "%" +
                    " download=" + Math.Round(session.DownloadProgress * 100) + "%)");
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg open still waiting (" + elapsedSeconds + "s/" + (int)OpenTimeout.TotalSeconds + "s, playback session unavailable: " + ex.GetType().Name + ")");
            }
        }

        private bool IsCurrentOpen(long generation, CancellationToken token)
        {
            return !_disposed && !token.IsCancellationRequested &&
                generation == Interlocked.Read(ref _openGeneration) && !_openFailed;
        }

        /// <summary>Finds a 416 from the stream anywhere in the exception
        /// chain: FFmpegInteropX may surface a stream failure wrapped
        /// (COM/Aggregate), so the type is searched, not just caught.</summary>
        private static bool TryFindRangeNotSatisfiable(Exception ex, out HttpRangeNotSatisfiableException found)
        {
            found = null;
            var current = ex;
            var depth = 0;
            while (current != null && depth < 5)
            {
                var match = current as HttpRangeNotSatisfiableException;
                if (match != null)
                {
                    found = match;
                    return true;
                }
                var aggregate = current as AggregateException;
                if (aggregate != null)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        HttpRangeNotSatisfiableException nested;
                        if (TryFindRangeNotSatisfiable(inner, out nested))
                        {
                            found = nested;
                            return true;
                        }
                    }
                }
                current = current.InnerException;
                depth++;
            }
            return false;
        }

        private void FailOpen(long generation, string message, string errorKind, int httpStatus = 0)
        {
            if (generation != Interlocked.Read(ref _openGeneration) || _disposed || _openFailed) return;
            _openFailed = true;
            _playWhenOpened = false;
            // Every failure that reaches the page must carry a real kind:
            // the hybrid player falls back on "player.ended" + errorKind,
            // and a missing kind used to surface there as "unknown".
            _lastErrorKind = string.IsNullOrEmpty(errorKind) ? "OpenError" : errorKind;
            _lastHttpStatus = httpStatus;
            Log.Write("FFmpeg open failed (" + _lastErrorKind + ", class=" +
                PlaybackErrorClassifier.Classify(_lastErrorKind, _lastHttpStatus) +
                (_lastHttpStatus > 0 ? ", http=" + _lastHttpStatus : string.Empty) +
                ") at " + Math.Round(_lastPositionSeconds) +
                "s hwdec=" + _hardwareDecodingRequested);
            CancelPendingOpen();
            try
            {
                if (_mediaPlayer != null) _mediaPlayer.Pause();
            }
            catch (Exception ex) { Log.Error("Clearing failed FFmpeg media source failed", ex); }
            if (_view != null) SetViewOpacity(0);
            ClearCurrentSource();
            RaiseState("error", message);
            RaiseEnded("error", message);
        }

        private static string RequestedDecoderLabel(bool hardwareDecoding, string decoderMode)
        {
            if (!hardwareDecoding || decoderMode == "software")
                return "software requested (hwdec=" + hardwareDecoding + ", mode=" + (decoderMode ?? "system") + ")";
            if (decoderMode == "d3d11")
                return "FFmpeg D3D11 hardware requested (hwdec=true, mode=d3d11)";
            return "System hardware requested (hwdec=true, mode=system)";
        }

        // The kind for an open failure is the exception type + HResult only.
        // Never the message: it may carry the stream URL or a token.
        private static string ClassifyOpenError(Exception ex)
        {
            if (ex == null) return "OpenError";
            return ex.GetType().Name + ":0x" + ex.HResult.ToString("X8");
        }

        // Round A item 2: the HTTP status, where the failing layer named
        // one in its exception message — HttpRangeStream's
        // EnsureSuccessStatusCode ("Response status code does not
        // indicate success: 404 …"), an "HTTP 403 …" IOException, or
        // FFmpeg's own "Server returned 404 Not Found" / "HTTP error
        // 403 Forbidden" when it fetched the URI itself. Only the
        // three-digit integer is extracted; the message itself is
        // never logged here (it may carry the stream URL or a token —
        // DescribeOpenException redacts it for the log line). Returns
        // 0 when no status is visible on this path, which the
        // classifier treats as "kind only".
        private static readonly Regex[] HttpStatusPatterns =
        {
            new Regex(@"\bHTTP(?:\s+error)?\s+(\d{3})\b", RegexOptions.IgnoreCase),
            new Regex(@"\bServer returned\s+(\d{3})\b", RegexOptions.IgnoreCase),
            new Regex(@"\bstatus code[^\d]{0,40}(\d{3})\b", RegexOptions.IgnoreCase),
        };

        private static int TryParseHttpStatus(Exception ex)
        {
            var current = ex;
            var depth = 0;
            while (current != null && depth < 5)
            {
                var status = ParseHttpStatusMessage(current.Message);
                if (status > 0) return status;
                var aggregate = current as AggregateException;
                if (aggregate != null)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        status = TryParseHttpStatus(inner);
                        if (status > 0) return status;
                    }
                }
                current = current.InnerException;
                depth++;
            }
            return 0;
        }

        private static int ParseHttpStatusMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return 0;
            foreach (var pattern in HttpStatusPatterns)
            {
                var match = pattern.Match(message);
                int status;
                if (match.Success && int.TryParse(match.Groups[1].Value, out status) &&
                    status >= 400 && status < 600)
                    return status;
            }
            return 0;
        }

        // Type + HResult + the exception messages, with any URL redacted.
        // The message may carry the stream URL or a token, so it is never
        // logged raw — but type + HResult alone left an instant 0x80004005
        // (E_FAIL) indistinguishable from a network timeout, and the inner
        // message is what names the real failure class.
        private static string DescribeOpenException(Exception ex)
        {
            if (ex == null) return "null";
            var description = DescribeOneException(ex);
            var inner = ex.InnerException;
            var depth = 0;
            while (inner != null && depth < 3)
            {
                description += " inner=" + DescribeOneException(inner);
                inner = inner.InnerException;
                depth++;
            }
            return description;
        }

        private static string DescribeOneException(Exception ex)
        {
            var description = ex.GetType().Name + " HResult=0x" + ex.HResult.ToString("X8");
            if (!string.IsNullOrEmpty(ex.Message))
            {
                var message = RedactUrls(ex.Message);
                if (message.Length > 500) message = message.Substring(0, 500) + "...";
                description += " msg=\"" + message + "\"";
            }
            return description;
        }

        // Replaces any http(s)://... token (which may carry a query string
        // or token) with "(url)"; the rest of the message is diagnostic text.
        private static string RedactUrls(string message)
        {
            var result = message;
            foreach (var scheme in new[] { "https://", "http://" })
            {
                int index;
                while ((index = result.IndexOf(scheme, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    var end = index;
                    while (end < result.Length && !char.IsWhiteSpace(result[end])) end++;
                    result = result.Substring(0, index) + "(url)" + result.Substring(end);
                }
            }
            return result;
        }

        // Reports the decoder FFmpeg actually selected for each video stream
        // (FFmpegD3D11HardwareDecoder vs FFmpegSoftwareDecoder vs
        // SystemDecoder), with the hardware-availability status. Only
        // meaningful once playback has started — FFmpegInteropX itself notes
        // VideoStreamInfo shows the actual decoder after playback starts —
        // so this is called when the video is ready and on failure, never
        // at open time, when only the requested mode is known.
        private void LogActualDecoder(string context)
        {
            try
            {
                var source = _ffmpegSource;
                if (source == null)
                {
                    Log.Write("FFmpeg decoder (" + context + "): no stream info available");
                    return;
                }
                if (source.VideoStreams == null || source.VideoStreams.Count == 0)
                {
                    Log.Write("FFmpeg decoder (" + context + "): no video stream info available");
                }
                if (source.VideoStreams != null) foreach (var stream in source.VideoStreams)
                {
                    // Format details are log-only diagnostics for the
                    // slow-rate (0.85x) investigation: fps/bitrate/
                    // bit depth/HDR separate an encode-throughput
                    // ceiling from an audio-clock or starvation cause.
                    // FFmpegInteropX exposes no codec profile, so
                    // bitsPerSample + HDR flags are the Main10 signal.
                    Log.Write("FFmpeg decoder (" + context + "): actual=" + stream.DecoderEngine +
                        " hwAccel=" + stream.HardwareDecoderStatus +
                        " codec=" + (stream.CodecName ?? string.Empty) +
                        " size=" + stream.PixelWidth + "x" + stream.PixelHeight +
                        " fps=" + stream.FramesPerSecond.ToString("F3", CultureInfo.InvariantCulture) +
                        " bitrate=" + stream.Bitrate +
                        " bitsPerSample=" + stream.BitsPerSample +
                        " hdrMetadata=" + stream.HasHdrMetadata +
                        " hdrActive=" + stream.IsHdrActive +
                        " requested=" + (_hardwareDecodingRequested ? "D3D11 hardware" : "software"));
                }
                if (source.AudioStreams != null)
                {
                    foreach (var stream in source.AudioStreams)
                    {
                        Log.Write("FFmpeg audio (" + context + "): codec=" + (stream.CodecName ?? string.Empty) +
                            " bitrate=" + stream.Bitrate +
                            " channels=" + stream.Channels +
                            " layout=" + (stream.ChannelLayout ?? string.Empty) +
                            " sampleRate=" + stream.SampleRate +
                            " bitsPerSample=" + stream.BitsPerSample +
                            " decoder=" + stream.DecoderEngine);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg decoder (" + context + "): could not read decoder info: " + ex.GetType().Name);
            }
        }

        /// <summary>Decisive decoder check (diagnostic only): public entry
        /// point for LogActualDecoder, so the stall detector in the
        /// ViewModel can snapshot the actual decoder at the stall moment
        /// through the player layers. Logs only; never changes the decoder.</summary>
        public void LogDecoder(string context)
        {
            LogActualDecoder(context);
        }

        // Diagnostic for the 0x0-size opens (log 35): at confirmation
        // time, record what the source itself offers — video stream count
        // and codecs from FFmpegInteropX, the session size, and whether
        // a natural-size event ever fired for this open. That separates
        // "no video stream in the source" (videoStreams=0) from "stream
        // present but no frame ever sized" (streams>0, naturalSizeSeen
        // false, session 0x0) from "a frame arrived then the size went
        // away" (naturalSizeSeen true, session 0x0). Per-stream encoded
        // dimensions are not read here: the VideoStreams API this code
        // uses exposes codec/decoder only, and the MediaStreamSource
        // descriptor route was not verified against the 2.1.0 surface,
        // so it is deliberately left out rather than guessed. Never
        // throws: any unreadable source logs its exception type instead.
        private void LogVideoSourceInfo(string context, MediaPlaybackSession session)
        {
            try
            {
                var source = _ffmpegSource;
                var count = source == null || source.VideoStreams == null ? 0 : source.VideoStreams.Count;
                var codecs = string.Empty;
                if (count > 0)
                {
                    foreach (var stream in source.VideoStreams)
                    {
                        if (codecs.Length > 0) codecs += ",";
                        codecs += stream.CodecName ?? string.Empty;
                    }
                }
                Log.Write("FFmpeg video source (" + context + "): videoStreams=" + count + " codecs=[" + codecs + "]" +
                    " sessionSize=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight +
                    " naturalSizeSeen=" + _naturalVideoSizeSeen);
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg video source (" + context + "): could not read source info: " + ex.GetType().Name);
            }
        }

        // One-line memory snapshot for the heartbeat (every 3rd) and the
        // open baseline: app usage/limit/level from MemoryManager, plus
        // the open count, the number of MediaPlayers ever created, and
        // the last surface opacity (tracked in SetViewOpacity — the view
        // itself is never read from a heartbeat thread). Never throws:
        // "mem=n/a" if the counters cannot be read. No URLs or tokens.
        private string MemorySnapshot()
        {
            try
            {
                var usage = MemoryManager.AppMemoryUsage;
                var limit = MemoryManager.AppMemoryUsageLimit;
                var usageMb = usage / (1024 * 1024);
                var limitMb = limit / (1024 * 1024);
                var pct = limit == 0 ? 0 : (int)(usage * 100 / limit);
                return "FFmpeg memory: usage=" + usageMb + "MB limit=" + limitMb + "MB pct=" + pct + "% level=" + MemoryManager.AppMemoryUsageLevel +
                    " opens=" + Interlocked.Read(ref _openGeneration) +
                    " players=" + Interlocked.Read(ref _mediaPlayerCreated) +
                    " surface=" + (_surfaceOpacity >= 0.5 ? "1" : "0");
            }
            catch (Exception)
            {
                return "mem=n/a";
            }
        }

        // Output-degradation constriction reason for the ready line; "n/a"
        // if the policy state cannot be read.
        private static string ConstrictionReason(MediaPlaybackSession session)
        {
            try { return session.GetOutputDegradationPolicyState().VideoConstrictionReason.ToString(); }
            catch (Exception) { return "n/a"; }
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
            catch (Exception ex) { Log.Error("Clearing FFmpeg media source failed", ex); }
            DisposeCurrentSourceResources();
        }

        private void DisposeCurrentSourceResources()
        {
            try { _playbackItem = null; } catch (Exception ex) { Log.Error("Clearing FFmpeg playback item failed", ex); }
            // The FFmpegMediaSource must stay alive while its item plays; it is
            // only released here, after the player source was cleared above.
            // It may not implement IClosable; release it only if it does.
            try { (_ffmpegSource as IDisposable)?.Dispose(); } catch (Exception ex) { Log.Error("Closing FFmpeg media source failed", ex); }
            try { _randomAccessStream?.Dispose(); } catch (Exception ex) { Log.Error("Closing media stream failed", ex); }
            try { _rangeStream?.Dispose(); } catch (Exception ex) { Log.Error("Closing HTTP range stream failed", ex); }
            _ffmpegSource = null;
            _randomAccessStream = null;
            _rangeStream = null;
        }

        public void Stop()
        {
            // Diagnostic for M-C (log 35): Stop() logged nothing at all,
            // so a stale-page Dispose killing a new open was invisible in
            // the log. The generation logged here is the open being killed
            // (read before the increment); a later "Stop done" without a
            // matching "entered" — or an "entered" without "done" — means
            // Stop() threw part-way through. Diagnostic only; no behaviour
            // change.
            var killedGeneration = Interlocked.Read(ref _openGeneration);
            var stopStarted = DateTime.UtcNow;
            Log.Write("FFmpeg Stop entered (gen=" + killedGeneration + ")");
            Interlocked.Increment(ref _openGeneration);
            CancelPendingOpen();
            _openFailed = true;
            _playWhenOpened = false;
            if (_view != null) SetViewOpacity(0);
            ReleaseMediaPlayer();
            ClearPendingBuffering();
            RaiseState("stopped", null);
            Log.Write("FFmpeg Stop done (gen=" + killedGeneration + " took=" + Math.Round((DateTime.UtcNow - stopStarted).TotalMilliseconds) + "ms)");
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
            try
            {
                var from = _mediaPlayer.PlaybackSession.Position.TotalSeconds;
                _mediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(seconds);
                InvalidateRateBaseline();
                Log.Write("FFmpeg seek: from=" + from.ToString("F1", CultureInfo.InvariantCulture) + "s to=" + seconds.ToString("F1", CultureInfo.InvariantCulture) + "s");
            }
            catch (Exception ex) { Log.Error("Seeking FFmpeg playback failed", ex); }
        }
        public void SetVolume(int volume) { if (_mediaPlayer != null) _mediaPlayer.Volume = Math.Max(0, Math.Min(100, volume)) / 100.0; }
        public void SetMute(bool muted) { if (_mediaPlayer != null) _mediaPlayer.IsMuted = muted; }
        public void SetRate(double rate)
        {
            if (_mediaPlayer == null || rate <= 0) return;
            try
            {
                _mediaPlayer.PlaybackSession.PlaybackRate = Math.Max(0.25, Math.Min(4.0, rate));
                Log.Write("FFmpeg rate: " + _mediaPlayer.PlaybackSession.PlaybackRate);
            }
            catch (Exception ex) { Log.Error("Setting playback rate failed", ex); }
        }

        // Track selection goes through the MediaPlaybackItem FFmpeg produced.
        // Ids are the index in the audio/subtitle list (-1 for none); the page
        // gets the same ids in the "player.tracks" event.
        public void SetAudioTrack(int trackId)
        {
            try
            {
                var item = _playbackItem;
                if (item == null || trackId < 0 || trackId >= item.AudioTracks.Count) return;
                item.AudioTracks.SelectedIndex = trackId;
                RefreshTracks();
            }
            catch (Exception ex) { Log.Error("Selecting FFmpeg audio track failed", ex); }
        }
        public void SetSubtitleTrack(int trackId)
        {
            try
            {
                var item = _playbackItem;
                if (item == null) return;
                for (var i = 0; i < item.TimedMetadataTracks.Count; i++)
                {
                    item.TimedMetadataTracks.SetPresentationMode((uint)i, i == trackId
                        ? TimedMetadataTrackPresentationMode.PlatformPresented
                        : TimedMetadataTrackPresentationMode.Disabled);
                }
                RefreshTracks();
            }
            catch (Exception ex) { Log.Error("Selecting FFmpeg subtitle track failed", ex); }
        }
        // FFmpegInteropX exposes stream delays on the media source, but the
        // page only ever sets them to 0 in practice; keep them harmless.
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
            catch (Exception ex) { Log.Error("Pausing FFmpeg playback for cleanup failed", ex); }

            // Detach the source and rendering surface before disposing the source/player. Keeping
            // the surface bound to a stopped player can retain decoder/GPU resources after exit.
            try { player.Source = null; }
            catch (Exception ex) { Log.Error("Clearing FFmpeg media source for cleanup failed", ex); }
            try { if (_view != null) _view.SetMediaPlayer(null); }
            catch (Exception ex) { Log.Error("Detaching the media surface failed", ex); }
            DisposeCurrentSourceResources();

            player.MediaFailed -= OnMediaFailed;
            player.MediaEnded -= OnMediaEnded;
            player.MediaOpened -= OnMediaOpened;
            player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
            player.PlaybackSession.PositionChanged -= OnPositionChanged;
            player.PlaybackSession.NaturalDurationChanged -= OnNaturalDurationChanged;
            player.PlaybackSession.NaturalVideoSizeChanged -= OnNaturalVideoSizeChanged;
            player.PlaybackSession.BufferingProgressChanged -= OnBufferingProgressChanged;
            player.PlaybackSession.BufferingStarted -= OnBufferingStarted;
            player.PlaybackSession.BufferingEnded -= OnBufferingEnded;
            try { player.Dispose(); }
            catch (Exception ex) { Log.Error("Disposing FFmpeg playback failed", ex); }
            _mediaPlayer = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _openGeneration);
            CancelPendingOpen();
            StopHeartbeatTimer();
            ReleaseMediaPlayer();
            _view = null;
        }

        private void OnMediaOpened(MediaPlayer sender, object args)
        {
            if (_disposed || _openFailed || !_playWhenOpened || !ReferenceEquals(sender, _mediaPlayer)) return;
            _playWhenOpened = false;
            try
            {
                // FastSeek needs the session: hand FFmpeg the player's session
                // once the item has opened.
                try
                {
                    if (_ffmpegSource != null) _ffmpegSource.PlaybackSession = sender.PlaybackSession;
                }
                catch (Exception ex) { Log.Write("Assigning the FFmpeg playback session failed: " + ex.Message); }
                if (_pendingStartSeconds > 0)
                    sender.PlaybackSession.Position = TimeSpan.FromSeconds(_pendingStartSeconds);
                sender.Play();
                Log.Write("FFmpeg media source opened; starting playback");
                // F8: Play() returning does not mean playback started —
                // verify it a few seconds later (see
                // VerifyPlayStartedAsync).
                _ = VerifyPlayStartedAsync(Interlocked.Read(ref _openGeneration));
                RefreshTracks();
            }
            catch (Exception ex)
            {
                Log.Write("Starting opened FFmpeg media failed: " + DescribeOpenException(ex) +
                    " hwdec=" + _hardwareDecodingRequested + " at " + Math.Round(_lastPositionSeconds) + "s");
                FailOpen(Interlocked.Read(ref _openGeneration), "FFmpeg could not start playback.", "StartFailed");
            }
        }

        // F8: Play() returning does not mean playback started (log 27
        // session A sat Paused at 0s with no error line). Five seconds
        // after OnMediaOpened, a still-Paused session that never
        // confirmed gets one Play() retry with an explicit log line,
        // and a second check 5s later only logs the outcome — the
        // open watchdog owns any failure. The retry shares the
        // watchdog's _pausedKickDone flag (with its position/elapsed
        // tracking), so a frozen start gets exactly one Play() retry
        // in total, whoever fires first, and the watchdog's early
        // failure still lands 10s after that retry. A user pause
        // after confirmation (_readySent) is never overridden.
        private async Task VerifyPlayStartedAsync(long generation)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var view = _view;
                if (view == null) return;
                var retried = false;
                await view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || _openFailed || _readySent || _playbackConfirmedTicks != 0 || generation != Interlocked.Read(ref _openGeneration)) return;
                    var player = _mediaPlayer;
                    if (player == null) return;
                    MediaPlaybackSession session;
                    try { session = player.PlaybackSession; }
                    catch (Exception) { return; }
                    if (session == null || session.PlaybackState != MediaPlaybackState.Paused) return;
                    if (Interlocked.Exchange(ref _pausedKickDone, 1) != 0) return;
                    _pausedKickPositionSeconds = session.Position.TotalSeconds;
                    _pausedKickElapsedSeconds = 5;
                    Log.Write("FFmpeg play did not start (state=Paused 5s after open, pos=" + Math.Round(session.Position.TotalSeconds) + "s); retrying Play() once");
                    try { player.Play(); }
                    catch (Exception ex) { Log.Error("FFmpeg play-start retry failed", ex); return; }
                    retried = true;
                });
                if (!retried) return;
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var retryView = _view;
                if (retryView == null) return;
                await retryView.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || _openFailed || generation != Interlocked.Read(ref _openGeneration)) return;
                    var player = _mediaPlayer;
                    if (player == null) return;
                    MediaPlaybackSession session;
                    try { session = player.PlaybackSession; }
                    catch (Exception) { return; }
                    if (session == null) return;
                    Log.Write("FFmpeg play-start retry result: state=" + session.PlaybackState + " pos=" + Math.Round(session.Position.TotalSeconds) + "s");
                });
            }
            catch (Exception ex)
            {
                Log.Error("FFmpeg play-start check failed", ex);
            }
        }

        private void RefreshTracks()
        {
            try
            {
                var source = _ffmpegSource;
                var item = _playbackItem;
                if (source == null || item == null) return;
                var payload = new JsonObject();
                var audio = new JsonArray();
                var currentAudio = item.AudioTracks != null ? item.AudioTracks.SelectedIndex : -1;
                var audioIndex = 0;
                foreach (var stream in source.AudioStreams)
                {
                    var entry = new JsonObject();
                    entry.SetNamedValue("id", JsonValue.CreateNumberValue(audioIndex));
                    entry.SetNamedValue("name", JsonValue.CreateStringValue(stream.Name ?? string.Empty));
                    entry.SetNamedValue("selected", JsonValue.CreateBooleanValue(audioIndex == currentAudio));
                    if (!string.IsNullOrEmpty(stream.Language))
                        entry.SetNamedValue("lang", JsonValue.CreateStringValue(stream.Language));
                    if (!string.IsNullOrEmpty(stream.CodecName))
                        entry.SetNamedValue("codec", JsonValue.CreateStringValue(stream.CodecName));
                    audio.Add(entry);
                    audioIndex++;
                }
                var subtitles = new JsonArray();
                var currentSubtitle = -1;
                if (item.TimedMetadataTracks != null)
                {
                    for (var i = 0; i < item.TimedMetadataTracks.Count; i++)
                    {
                        if (item.TimedMetadataTracks.GetPresentationMode((uint)i) == TimedMetadataTrackPresentationMode.PlatformPresented)
                            currentSubtitle = i;
                    }
                }
                var subtitleIndex = 0;
                foreach (var stream in source.SubtitleStreams)
                {
                    var entry = new JsonObject();
                    entry.SetNamedValue("id", JsonValue.CreateNumberValue(subtitleIndex));
                    entry.SetNamedValue("name", JsonValue.CreateStringValue(stream.Name ?? string.Empty));
                    entry.SetNamedValue("selected", JsonValue.CreateBooleanValue(subtitleIndex == currentSubtitle));
                    if (!string.IsNullOrEmpty(stream.Language))
                        entry.SetNamedValue("lang", JsonValue.CreateStringValue(stream.Language));
                    if (!string.IsNullOrEmpty(stream.CodecName))
                        entry.SetNamedValue("codec", JsonValue.CreateStringValue(stream.CodecName));
                    subtitles.Add(entry);
                    subtitleIndex++;
                }
                payload.SetNamedValue("audio", audio);
                payload.SetNamedValue("subtitles", subtitles);
                payload.SetNamedValue("audioId", JsonValue.CreateNumberValue(currentAudio));
                payload.SetNamedValue("subtitleId", JsonValue.CreateNumberValue(currentSubtitle));
                Raise("player.tracks", payload);
            }
            catch (Exception ex)
            {
                Log.Error("Reading FFmpeg tracks failed", ex);
            }
        }

        private void OnNaturalVideoSizeChanged(MediaPlaybackSession sender, object args)
        {
            _naturalVideoSizeSeen = true;
            SignalVideoReady(sender);
        }

        private void SignalVideoReady(MediaPlaybackSession session)
        {
            // Diagnostic only: every readiness check logs its inputs, so
            // a later log shows whether a check was rejected for the
            // state, for a zero video size, or for a stale/failed open —
            // the two failure modes the open-timeout investigation could
            // not tell apart. Acceptance is already logged below as
            // "video track ready". No behaviour change.
            Log.Write("FFmpeg video readiness check: state=" + session.PlaybackState +
                " size=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight +
                " readySent=" + _readySent + " openFailed=" + _openFailed + " disposed=" + _disposed);
            // Playing is required for a first confirmation; once
            // playback already confirmed advancing (ready gate held
            // at 0x0), a size arriving while Paused also releases
            // the gate — the open has proven itself either way.
            if (_disposed || _openFailed || _readySent ||
                (session.PlaybackState != MediaPlaybackState.Playing &&
                 !(_playbackConfirmedTicks != 0 &&
                   (session.PlaybackState == MediaPlaybackState.Paused ||
                    session.PlaybackState == MediaPlaybackState.Buffering))) ||
                session.NaturalVideoHeight == 0 || session.NaturalVideoWidth == 0)
                return;

            _readySent = true;
            _confirmedGeneration = Interlocked.Read(ref _openGeneration);
            CancelPendingOpen();
            Log.Write("FFmpeg video track ready (" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + ") constriction=" + ConstrictionReason(session));
            LogActualDecoder("ready");
            LogVideoSourceInfo("ready", session);
            Raise("player.ready", new JsonObject());
            if (_view != null) SetViewOpacity(1);
        }

        // Playback itself proved the open: the watchdog saw Playing with
        // a position advancing past the previous tick, while the
        // video-size gate in SignalVideoReady never fired (size stayed
        // 0, or the Playing transition never arrived with a size).
        //
        // Round A item 5 (ready gate): advancing audio at 0x0 is NOT
        // ready. The old code raised player.ready here and revealed
        // the surface, which reset the ViewModel recovery ladder
        // before the 30s size guard failed the open to VLC — a false
        // success that burned the episode's retry/refresh markers.
        // Now, with a video stream present but no size, confirmation
        // is recorded internally only (heartbeat/black-screen seek
        // keep running) and ready/surface wait for a non-zero size
        // (SignalVideoReady) or the existing 30s size guard
        // (FailIfVideoStillMissingAsync -> VideoSizeZero -> VLC).
        // The one bounded exception is a source with no video stream
        // at all (audio-only): it can never produce a size, so ready
        // is raised here at once — but the surface stays hidden,
        // there is no picture to reveal. A genuinely stuck open
        // never reaches here: no advance means no confirmation, and
        // the watchdog still fails it at 30s.
        private void ConfirmOpenByPlayback(long generation, MediaPlaybackSession session)
        {
            if (_disposed || _openFailed || _readySent || generation != Interlocked.Read(ref _openGeneration)) return;
            // Idempotent per open: the watchdog ticks again while the
            // size gate is held, and must not restart the guard.
            if (_playbackConfirmedTicks != 0 && _confirmedGeneration == generation) return;
            _confirmedGeneration = generation;
            _playbackConfirmedTicks = DateTime.UtcNow.Ticks;
            _confirmedPositionSeconds = session.Position.TotalSeconds;
            CancelPendingOpen();
            Log.Write("FFmpeg open confirmed by playback (state=" + session.PlaybackState +
                " pos=" + Math.Round(session.Position.TotalSeconds) + "s" +
                " size=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + ")");
            LogActualDecoder("playback-confirmed");
            LogVideoSourceInfo("playback-confirmed", session);
            if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
            {
                _readySent = true;
                Raise("player.ready", new JsonObject());
                if (_view != null) SetViewOpacity(1);
                return;
            }
            _videoSizeWasZero = true;
            if (!HasVideoStream())
            {
                // Bounded audio-only exception (see above): no video
                // stream exists, so no size can ever arrive.
                _readySent = true;
                Log.Write("FFmpeg ready gate: audio-only source (no video stream); raising ready without a video size, surface stays hidden");
                Raise("player.ready", new JsonObject());
                return;
            }
            Log.Write("FFmpeg ready gate held: playback advancing at 0x0; ready and surface wait for a video size, falling back to VLC if size stays 0x0 for 30s");
            _ = FailIfVideoStillMissingAsync(generation);
        }

        // True when the opened source carries at least one video
        // stream. Unreadable source info counts as "has video": the
        // size guard then owns the outcome, so an odd path is bounded
        // by the guard instead of being declared audio-only.
        private bool HasVideoStream()
        {
            try
            {
                var source = _ffmpegSource;
                if (source == null || source.VideoStreams == null) return true;
                return source.VideoStreams.Count > 0;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // A3 + Round A item 5: the open was confirmed by playback
        // (audio advancing) but no video size ever appeared, and the
        // ready gate is holding ready/surface. Give the picture 30s
        // to show up; if it still has not, fail the open so the
        // hybrid player falls back to VLC — FailOpen raises
        // player.ended with reason=error, which the hybrid treats as
        // a fallback trigger. This guard is the bounded exception
        // that keeps the gate from hanging an odd path forever.
        // Generation-guarded on the UI thread before any action.
        // F7: Paused at 30s no longer skips the fallback outright (the
        // old code left an audio-only open stuck forever in exactly the
        // state that precedes a black screen). It retries Play() once
        // and re-checks after 10s; still no picture means the same
        // fallback as the Playing case, whatever the state is then.
        private async Task FailIfVideoStillMissingAsync(long generation)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                var view = _view;
                if (view == null) return;
                var retryPaused = false;
                await view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || generation != Interlocked.Read(ref _openGeneration) || _openFailed || _readySent || _playbackConfirmedTicks == 0) return;
                    var session = _mediaPlayer == null ? null : _mediaPlayer.PlaybackSession;
                    if (session == null) return;
                    if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
                    {
                        Log.Write("FFmpeg video size appeared before 30s fallback (" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + "); no fallback");
                        // Release the ready gate (no-op if ready
                        // already went out via SignalVideoReady).
                        SignalVideoReady(session);
                        return;
                    }
                    if (session.PlaybackState == MediaPlaybackState.Paused)
                    {
                        Log.Write("FFmpeg video-size fallback: state=Paused at 30s after confirm; retrying Play() once and re-checking in 10s");
                        try
                        {
                            var player = _mediaPlayer;
                            if (player != null) player.Play();
                        }
                        catch (Exception ex) { Log.Error("FFmpeg video-size fallback Play() retry failed", ex); }
                        retryPaused = true;
                        return;
                    }
                    FailOpen(generation, "The stream plays audio but no video picture appeared within 30 seconds.", "VideoSizeZero");
                });
                if (!retryPaused) return;
                await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                var retryView = _view;
                if (retryView == null) return;
                await retryView.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || generation != Interlocked.Read(ref _openGeneration) || _openFailed || _readySent || _playbackConfirmedTicks == 0) return;
                    var session = _mediaPlayer == null ? null : _mediaPlayer.PlaybackSession;
                    if (session == null) return;
                    if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
                    {
                        Log.Write("FFmpeg video size appeared after Paused Play() retry (" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + "); no fallback");
                        SignalVideoReady(session);
                        return;
                    }
                    Log.Write("FFmpeg video size still 0x0 after Paused Play() retry; falling back to VLC");
                    FailOpen(generation, "The stream plays audio but no video picture appeared within 30 seconds.", "VideoSizeZero");
                });
            }
            catch (Exception ex)
            {
                Log.Error("FFmpeg video-size fallback check failed", ex);
            }
        }

        // A2/F7: one same-position seek if the open was confirmed by
        // playback with no video size and the picture still has not
        // appeared 15s later while the position keeps advancing — a
        // nudge that can unstick a decoder/render path that never
        // produced a first frame. Once only (atomic Exchange, last
        // in the condition chain), generation-guarded, and never
        // through the public Seek() (its log line would read as a
        // user seek). Timer-driven (called from OnHeartbeatTimerTick):
        // the old trigger lived in OnPositionChanged, so it could
        // never fire once position events stopped — the exact freeze
        // it was meant to unstick.
        private void TryBlackScreenRecovery(MediaPlaybackSession session, long nowTicks)
        {
            if (_disposed || _openFailed || _playbackConfirmedTicks == 0 ||
                session.PlaybackState != MediaPlaybackState.Playing ||
                session.NaturalVideoWidth != 0 || session.NaturalVideoHeight != 0 ||
                nowTicks - _playbackConfirmedTicks < TimeSpan.TicksPerSecond * 15 ||
                session.Position.TotalSeconds <= _confirmedPositionSeconds ||
                _confirmedGeneration != Interlocked.Read(ref _openGeneration) ||
                Interlocked.Exchange(ref _videoSizeSeekDone, 1) != 0)
                return;
            var confirmedAgoSeconds = (nowTicks - _playbackConfirmedTicks) / TimeSpan.TicksPerSecond;
            Log.Write("FFmpeg black-screen recovery: same-position seek at pos=" + session.Position.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s size=0x0 (confirmed " + confirmedAgoSeconds + "s ago, confirmedPos=" + _confirmedPositionSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s)");
            try
            {
                var player = _mediaPlayer;
                if (player != null && ReferenceEquals(session, player.PlaybackSession))
                {
                    session.Position = session.Position;
                    if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
                        Log.Write("FFmpeg black-screen recovery: size after seek=" + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + " (was 0x0, pos=" + Math.Round(session.Position.TotalSeconds) + "s)");
                    else
                        Log.Write("FFmpeg black-screen recovery: size still 0x0 after seek (pos=" + Math.Round(session.Position.TotalSeconds) + "s)");
                }
            }
            catch (Exception ex) { Log.Error("FFmpeg black-screen recovery seek failed", ex); }
        }

        // A1: periodic video-size re-check after the open was confirmed,
        // from the winning heartbeat CAS in OnPositionChanged. The
        // heartbeat proves the position is advancing, not that a picture
        // exists: log once per heartbeat while the size stays 0x0, and
        // once when a size appears after having been 0x0 at confirmation.
        private void CheckVideoSizeAfterReady(MediaPlaybackSession session)
        {
            if (_disposed || _openFailed) return;
            if (_confirmedGeneration != Interlocked.Read(ref _openGeneration)) return;
            if (session.NaturalVideoWidth != 0 && session.NaturalVideoHeight != 0)
            {
                if (_videoSizeWasZero)
                {
                    _videoSizeWasZero = false;
                    Log.Write("FFmpeg video size appeared after ready: " + session.NaturalVideoWidth + "x" + session.NaturalVideoHeight + " (was 0x0)");
                    // The audio-only ready exception kept the surface
                    // hidden; a size arriving after all reveals it.
                    if (_readySent && _view != null) SetViewOpacity(1);
                }
                return;
            }
            // _playbackConfirmedTicks is only set by ConfirmOpenByPlayback;
            // a SignalVideoReady open never had a 0x0 confirmation to age
            // against, so there is nothing meaningful to log here.
            if (_playbackConfirmedTicks == 0) return;
            var confirmedAgoSeconds = (DateTime.UtcNow.Ticks - _playbackConfirmedTicks) / TimeSpan.TicksPerSecond;
            Log.Write("FFmpeg video size still 0x0 (pos=" + Math.Round(session.Position.TotalSeconds) + "s, confirmed " + confirmedAgoSeconds + "s ago)");
        }

        private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            // Playback callbacks may arrive after Stop() or on a media worker thread.
            if (_disposed || _openFailed) return;
            // Leaving Playing (pause, buffering, stop) breaks the wall-clock
            // continuity the rate check needs: the next heartbeat's interval
            // would include non-playing time and read as slow playback.
            // Invalidate the baseline so the first heartbeat after the
            // return to Playing re-baselines instead of computing a rate.
            if (sender.PlaybackState != MediaPlaybackState.Playing) InvalidateRateBaseline();
            if (sender.PlaybackState == MediaPlaybackState.Playing)
            {
                SignalVideoReady(sender);
                RaiseState("playing", null);
                // BufferingProgress rarely reaches 100% while streaming,
                // so tell the page buffering is complete once we are playing.
                // Marking 100 as sent also supersedes any pending percent
                // and dedups later raw 100% events against it.
                MarkBufferingSent(100);
                RaiseBufferingPercent(100);
            }
            else if (sender.PlaybackState == MediaPlaybackState.Buffering)
            {
                FlushPendingBuffering();
                RaiseState("buffering", null);
            }
            else if (sender.PlaybackState == MediaPlaybackState.Paused)
            {
                FlushPendingBuffering();
                RaiseState("paused", null);
            }
            else
            {
                FlushPendingBuffering();
                RaiseState("stopped", null);
            }
        }
        private void OnPositionChanged(MediaPlaybackSession sender, object args)
        {
            // Keep the freshest position for failure logs even when the
            // progress event below is coalesced.
            _lastPositionSeconds = Math.Max(0, sender.Position.TotalSeconds);
            // Playback heartbeat: the only periodic proof the picture is
            // still advancing. FFmpegInteropX exposes no dropped-frame
            // counter (its public API is stream info only), and neither
            // does MediaPlaybackSession, so a heartbeat whose position
            // stops moving while the state stays Playing is the stall
            // signal — plus buffering/download progress for the cause.
            var now = DateTime.UtcNow;
            Interlocked.Increment(ref _positionChangedSinceHeartbeat);
            Interlocked.Increment(ref _positionChangedSinceTimerHeartbeat);
            var previousEventTicks = Interlocked.Exchange(ref _lastPositionChangedTicks, now.Ticks);
            var previousHeartbeat = Interlocked.Read(ref _lastHeartbeatTicks);
            if ((_readySent || _playbackConfirmedTicks != 0) && sender.PlaybackState == MediaPlaybackState.Playing &&
                now.Ticks - previousHeartbeat >= TimeSpan.TicksPerSecond * 10 &&
                Interlocked.CompareExchange(ref _lastHeartbeatTicks, now.Ticks, previousHeartbeat) == previousHeartbeat)
            {
                // Count includes this event; gap is the silence before it, so a
                // heartbeat after quiet events still shows how long they were quiet.
                var eventCount = Interlocked.Exchange(ref _positionChangedSinceHeartbeat, 0);
                var lastGapMs = previousEventTicks == 0 ? -1 : (now.Ticks - previousEventTicks) / TimeSpan.TicksPerMillisecond;
                LogHeartbeat(sender, eventCount, lastGapMs);
                CheckVideoSizeAfterReady(sender);
            }
            // PositionChanged can fire several times per second. Coalesce progress updates so
            // the WebView bridge doesn't build a backlog on the Xbox renderer thread.
            var previous = Interlocked.Read(ref _lastPositionEventTicks);
            if (now.Ticks - previous < TimeSpan.TicksPerMillisecond * 250 ||
                Interlocked.CompareExchange(ref _lastPositionEventTicks, now.Ticks, previous) != previous)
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
        // F3: the timer tick itself. Runs on the UI thread every 10s
        // regardless of PositionChanged, so a frozen event stream still
        // leaves regular lines: events=0 with a growing lastGap proves
        // the events stopped, while a timerRate near 0x with events>0
        // proves the position itself stopped advancing. The tick is a
        // no-op outside confirmed Playing playback (the open watchdog
        // owns that phase), and it invalidates its own baseline on
        // leaving Playing so a pause never reads as slow playback.
        // The heartbeat line itself is diagnostic; the tick also feeds
        // the shared slow-rate verdict (F1) and the black-screen
        // recovery (F7), which are the behaviour changes.
        private void OnHeartbeatTimerTick(object sender, object e)
        {
            if (_disposed || _openFailed) return;
            var player = _mediaPlayer;
            if (player == null) return;
            MediaPlaybackSession session;
            try { session = player.PlaybackSession; }
            catch (Exception) { return; }
            if (session == null) return;
            if ((!_readySent && _playbackConfirmedTicks == 0) || session.PlaybackState != MediaPlaybackState.Playing)
            {
                _timerRateBaselineValid = false;
                return;
            }
            var now = DateTime.UtcNow;
            var eventCount = Interlocked.Exchange(ref _positionChangedSinceTimerHeartbeat, 0);
            var lastEventTicks = Interlocked.Read(ref _lastPositionChangedTicks);
            var lastGapMs = lastEventTicks == 0 ? -1 : (now.Ticks - lastEventTicks) / TimeSpan.TicksPerMillisecond;
            double? timerRate = null;
            var positionSeconds = session.Position.TotalSeconds;
            if (!_timerRateBaselineValid)
            {
                _timerRateBaselinePositionSeconds = positionSeconds;
                _timerRateBaselineTicks = now.Ticks;
                _timerRateBaselineValid = true;
            }
            else
            {
                var wallSeconds = (now.Ticks - _timerRateBaselineTicks) / (double)TimeSpan.TicksPerSecond;
                var deltaSeconds = positionSeconds - _timerRateBaselinePositionSeconds;
                _timerRateBaselinePositionSeconds = positionSeconds;
                _timerRateBaselineTicks = now.Ticks;
                // A backward jump is not slow playback, and a gap over
                // 30s (3x the tick period) mixes a stall with playing
                // time: drop the baseline and measure from the next tick.
                if (deltaSeconds >= 0 && wallSeconds > 0 && wallSeconds <= 30)
                    timerRate = deltaSeconds / wallSeconds;
                else
                    _timerRateBaselineValid = false;
            }
            LogTimerHeartbeat(session, eventCount, lastGapMs, timerRate);
            // F1: the timer's own rate sample feeds the same shared
            // verdict as the event heartbeat, so slow playback is
            // caught (and kicked) even when position events stop.
            if (timerRate.HasValue) ObserveRate(timerRate.Value, "timer", positionSeconds);
            else
            {
                _slowHeartbeatStreak = 0;
                _slowRateLogged = false;
            }
            // F7: the 0x0 size watch and the recovery seek ride the
            // timer too, so they keep working when position events
            // stop (the event heartbeat is their old, event-only host).
            CheckVideoSizeAfterReady(session);
            TryBlackScreenRecovery(session, now.Ticks);
        }

        private void LogTimerHeartbeat(MediaPlaybackSession session, long eventCount, long lastGapMs, double? timerRate)
        {
            try
            {
                // Same shape as the event heartbeat so one grep covers
                // both, with timerRate measured from the session itself
                // (not from events) and events counting PositionChanged
                // since the previous timer tick.
                Log.Write("FFmpeg timer heartbeat: state=" + session.PlaybackState +
                    " pos=" + session.Position.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture) + "s/" + Math.Round(session.NaturalDuration.TotalSeconds) + "s" +
                    " rate=" + session.PlaybackRate +
                    " timerRate=" + (timerRate.HasValue ? timerRate.Value.ToString("F3", CultureInfo.InvariantCulture) + "x" : "n/a") +
                    " buffering=" + Math.Round(session.BufferingProgress * 100) + "%" +
                    " download=" + Math.Round(session.DownloadProgress * 100) + "%" +
                    " events=" + eventCount +
                    " lastGap=" + (lastGapMs < 0 ? "n/a" : lastGapMs + "ms"));
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg timer heartbeat: could not read session: " + ex.GetType().Name);
            }
        }

        private void LogHeartbeat(MediaPlaybackSession session, long eventCount, long lastGapMs)
        {
            try
            {
                // BufferingProgress and DownloadProgress are 0..1 ratios
                // (Microsoft Learn: multiply by 100 for a percentage).
                // pos keeps three decimals so a ~0.59x clock can be told apart
                // from rounding; events counts PositionChanged since the
                // previous heartbeat and lastGap is the silence before the
                // event that triggered this heartbeat.
                Log.Write("FFmpeg heartbeat: state=" + session.PlaybackState +
                    " pos=" + session.Position.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture) + "s/" + Math.Round(session.NaturalDuration.TotalSeconds) + "s" +
                    " rate=" + session.PlaybackRate +
                    " buffering=" + Math.Round(session.BufferingProgress * 100) + "%" +
                    " download=" + Math.Round(session.DownloadProgress * 100) + "%" +
                    " events=" + eventCount +
                    " lastGap=" + (lastGapMs < 0 ? "n/a" : lastGapMs + "ms"));
                CheckSlowPlaybackRate(session);
                // Memory every third heartbeat (~30s) for the slow
                // deterioration / heavy-UI-after-many-films investigation.
                if (Interlocked.Increment(ref _heartbeatCount) % 3 == 0)
                    Log.Write(MemorySnapshot());
            }
            catch (Exception ex)
            {
                Log.Write("FFmpeg heartbeat: could not read session: " + ex.GetType().Name);
            }
        }

        // Measures the real advance rate from the position itself,
        // never from PlaybackRate (which stays 1 even while the clock
        // runs slow): (position now - position at the previous
        // heartbeat) / wall seconds between the two heartbeats. Each
        // valid sample — event-driven here, timer-driven in
        // OnHeartbeatTimerTick — goes to ObserveRate, so the two
        // sources confirm each other with one shared streak.
        private void CheckSlowPlaybackRate(MediaPlaybackSession session)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var positionSeconds = session.Position.TotalSeconds;
            if (!_rateBaselineValid)
            {
                // First heartbeat after an open, a seek, or a return to
                // Playing: the interval behind this heartbeat includes
                // start/resume/seek time, so it can never be a rate —
                // establish the baseline and measure from the next one.
                _rateBaselinePositionSeconds = positionSeconds;
                _rateBaselineTicks = nowTicks;
                _rateBaselineValid = true;
                return;
            }
            var wallSeconds = (nowTicks - _rateBaselineTicks) / (double)TimeSpan.TicksPerSecond;
            var deltaSeconds = positionSeconds - _rateBaselinePositionSeconds;
            // Advance the baseline on every heartbeat so each rate covers
            // exactly one heartbeat interval (~10s).
            _rateBaselinePositionSeconds = positionSeconds;
            _rateBaselineTicks = nowTicks;
            // A backward jump is not slow playback, and a gap over 30s
            // (3x the heartbeat period) proves position events went
            // missing, so the interval mixes a stall with playing time:
            // re-baseline instead of counting either as slow.
            if (deltaSeconds < 0 || wallSeconds <= 0 || wallSeconds > 30)
            {
                _slowHeartbeatStreak = 0;
                _slowRateLogged = false;
                return;
            }
            ObserveRate(deltaSeconds / wallSeconds, "events", positionSeconds);
        }

        // F1: shared slow-rate verdict for the event and timer
        // samples. Two consecutive samples below 0.5x log one
        // unmistakable line per slow episode and fire the single
        // resume kick; a sample back at or above 0.5x closes the
        // episode, so a later slow period logs again. The first valid
        // sample after a kick logs the kick's outcome, so every SLOW
        // line is followed in the log by an action and its result.
        private void ObserveRate(double rate, string source, double positionSeconds)
        {
            if (_slowKickOutcomePending)
            {
                _slowKickOutcomePending = false;
                Log.Write("FFmpeg slow-rate kick result: rate=" + rate.ToString("F3", CultureInfo.InvariantCulture) + "x src=" + source + " (" + (rate >= 0.5 ? "recovered" : "still slow") + ")");
            }
            if (rate < 0.5)
            {
                _slowHeartbeatStreak++;
                if (_slowHeartbeatStreak >= 2 && !_slowRateLogged)
                {
                    _slowRateLogged = true;
                    Log.Write("FFmpeg SLOW PLAYBACK RATE: rate=" + rate.ToString("F3", CultureInfo.InvariantCulture) + "x pos=" + positionSeconds.ToString("F1", CultureInfo.InvariantCulture) + "s src=" + source + " pageId=" + (_pageId ?? "n/a"));
                    // Decisive decoder check: the actual decoder at the
                    // slow moment — a switch to software mid-film shows
                    // in the next log, next to the SLOW line itself.
                    LogActualDecoder("slow-rate");
                    TrySlowRateKick(rate);
                }
            }
            else
            {
                _slowHeartbeatStreak = 0;
                _slowRateLogged = false;
            }
        }

        // F1: one pause/resume kick per open on confirmed slow
        // playback. Deliberately NOT an engine switch and NOT a
        // re-open: no source is reloaded and VLC is never engaged —
        // the same stream is paused once and resumed 0.5s later, and
        // the next measured rate logs whether it recovered. The kick
        // runs on the UI thread (MediaPlayer control calls belong
        // there); the 0.5s gap lets the pause take effect before the
        // resume instead of coalescing into a no-op. The outcome flag
        // is set only after the pause actually happened, so no rate
        // sample can be logged as the kick's result before the kick.
        private void TrySlowRateKick(double rate)
        {
            if (Interlocked.Exchange(ref _slowKickDone, 1) != 0) return;
            Log.Write("FFmpeg slow-rate kick: rate=" + rate.ToString("F3", CultureInfo.InvariantCulture) + "x confirmed slow; pausing once and resuming in 0.5s (single kick per open, no engine switch)");
            var view = _view;
            var generation = Interlocked.Read(ref _openGeneration);
            if (view == null) return;
            try
            {
                var ignored = view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || _openFailed || generation != Interlocked.Read(ref _openGeneration)) return;
                    var player = _mediaPlayer;
                    if (player == null) return;
                    MediaPlaybackSession session;
                    try { session = player.PlaybackSession; }
                    catch (Exception) { return; }
                    if (session == null || session.PlaybackState != MediaPlaybackState.Playing)
                    {
                        Log.Write("FFmpeg slow-rate kick skipped: state=" + (session == null ? "n/a" : session.PlaybackState.ToString()) + " (no longer playing)");
                        return;
                    }
                    try { player.Pause(); }
                    catch (Exception ex)
                    {
                        Log.Error("FFmpeg slow-rate kick pause failed", ex);
                        return;
                    }
                    _slowKickOutcomePending = true;
                    Log.Write("FFmpeg slow-rate kick: paused at pos=" + Math.Round(session.Position.TotalSeconds) + "s; resuming in 0.5s");
                    _ = ResumeAfterSlowKickAsync(generation);
                });
            }
            catch (Exception ex)
            {
                Log.Error("FFmpeg slow-rate kick failed", ex);
            }
        }

        private async Task ResumeAfterSlowKickAsync(long generation)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                var view = _view;
                if (view == null) return;
                await view.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    if (_disposed || _openFailed || generation != Interlocked.Read(ref _openGeneration)) return;
                    var player = _mediaPlayer;
                    if (player == null) return;
                    MediaPlaybackSession session;
                    try { session = player.PlaybackSession; }
                    catch (Exception) { return; }
                    if (session == null || session.PlaybackState != MediaPlaybackState.Paused)
                    {
                        Log.Write("FFmpeg slow-rate kick resume skipped: state=" + (session == null ? "n/a" : session.PlaybackState.ToString()));
                        return;
                    }
                    try
                    {
                        player.Play();
                        Log.Write("FFmpeg slow-rate kick: resumed at pos=" + Math.Round(session.Position.TotalSeconds) + "s");
                    }
                    catch (Exception ex)
                    {
                        Log.Error("FFmpeg slow-rate kick resume failed", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                Log.Error("FFmpeg slow-rate kick resume failed", ex);
            }
        }

        // Drops the rate baseline so the next heartbeat re-baselines
        // instead of measuring across the gap. Called on every Open
        // (new film/session), every Seek (position jump), and every
        // transition out of Playing (pause/buffering/stop) — the three
        // places a heartbeat interval would otherwise include time
        // that is not continuous playback. The black-screen recovery
        // same-position seek needs none of this: it sets Position to
        // its own value, so no jump ever reaches the baseline.
        private void InvalidateRateBaseline()
        {
            _rateBaselineValid = false;
            _timerRateBaselineValid = false;
            _slowHeartbeatStreak = 0;
            _slowRateLogged = false;
        }

        private void OnBufferingStarted(MediaPlaybackSession sender, object args)
        {
            // BufferingStarted/BufferingEnded mark the exact start/end of
            // a stall; the state machine already reports "buffering", but
            // without these the log cannot tell a rebuffer from a state
            // that was never left. Fires during the open too, at pos 0s.
            if (_disposed || _openFailed) return;
            Log.Write("FFmpeg buffering started at " + Math.Round(_lastPositionSeconds) + "s");
        }
        private void OnBufferingEnded(MediaPlaybackSession sender, object args)
        {
            if (_disposed || _openFailed) return;
            Log.Write("FFmpeg buffering ended at " + Math.Round(_lastPositionSeconds) + "s");
            FlushPendingBuffering();
        }
        private void OnBufferingProgressChanged(MediaPlaybackSession sender, object args)
        {
            var percent = (int)Math.Round(Math.Max(0, Math.Min(100, sender.BufferingProgress * 100)));
            var nowTicks = DateTime.UtcNow.Ticks;
            lock (_bufferingGateLock)
            {
                if (percent == _lastBufferingPercentSent)
                {
                    _pendingBufferingPercent = -1;
                    return;
                }
                if (percent != 0 && percent != 100 &&
                    Math.Abs(percent - _lastBufferingPercentSent) < 10 &&
                    nowTicks - _lastBufferingSentTicks < TimeSpan.TicksPerMillisecond * 250)
                {
                    // Latest wins; flushed on the next state transition
                    // or BufferingEnded (see _bufferingGateLock).
                    _pendingBufferingPercent = percent;
                    return;
                }
                _lastBufferingPercentSent = percent;
                _pendingBufferingPercent = -1;
                _lastBufferingSentTicks = nowTicks;
            }
            RaiseBufferingPercent(percent);
        }

        private void RaiseBufferingPercent(int percent)
        {
            var payload = new JsonObject();
            payload.SetNamedValue("percent", JsonValue.CreateNumberValue(percent));
            Raise("player.buffering", payload);
        }

        // Sends the latest coalesced percent, if any, so a transition
        // never leaves the page showing a stale buffering value.
        private void FlushPendingBuffering()
        {
            int pending;
            lock (_bufferingGateLock)
            {
                pending = _pendingBufferingPercent;
                _pendingBufferingPercent = -1;
                if (pending < 0 || pending == _lastBufferingPercentSent) return;
                _lastBufferingPercentSent = pending;
                _lastBufferingSentTicks = DateTime.UtcNow.Ticks;
            }
            RaiseBufferingPercent(pending);
        }

        private void MarkBufferingSent(int percent)
        {
            lock (_bufferingGateLock)
            {
                _lastBufferingPercentSent = percent;
                _pendingBufferingPercent = -1;
                _lastBufferingSentTicks = DateTime.UtcNow.Ticks;
            }
        }

        private void ClearPendingBuffering()
        {
            lock (_bufferingGateLock)
            {
                _pendingBufferingPercent = -1;
            }
        }

        private void ResetBufferingGate()
        {
            lock (_bufferingGateLock)
            {
                _lastBufferingPercentSent = -1;
                _pendingBufferingPercent = -1;
                _lastBufferingSentTicks = 0;
            }
        }
        private void OnMediaEnded(MediaPlayer sender, object args)
        {
            ClearPendingBuffering();
            _playWhenOpened = false;
            if (_view != null) SetViewOpacity(0);
            ClearCurrentSource();
            RaiseEnded("eof", null);
        }
        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            ClearPendingBuffering();
            var message = string.IsNullOrWhiteSpace(args.ErrorMessage) ? "FFmpeg could not play this media." : args.ErrorMessage;
            _lastErrorKind = args.Error.ToString();
            // A mid-playback MediaFailed carries no HTTP status; do not
            // let a status from an earlier open leak into its class.
            _lastHttpStatus = 0;
            try { _lastPositionSeconds = Math.Max(0, sender.PlaybackSession.Position.TotalSeconds); }
            catch (Exception) { /* fall back to the last throttled position */ }
            var extended = args.ExtendedErrorCode;
            var hr = extended == null ? "n/a" : "0x" + extended.HResult.ToString("X8");
            Log.Write("FFmpeg playback failed (" + args.Error + ") at " + Math.Round(_lastPositionSeconds) + "s hr=" + hr + ": " + RedactUrls(message) + " " + MemorySnapshot());
            LogActualDecoder("failed");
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
            // apart from other errors, and the ladder route by class
            // (Round A item 2). Never carries header values or URLs;
            // httpStatus is the bare integer when one was visible.
            if (reason == "error" && !string.IsNullOrEmpty(_lastErrorKind))
            {
                payload.SetNamedValue("errorKind", JsonValue.CreateStringValue(_lastErrorKind));
                payload.SetNamedValue("errorClass", JsonValue.CreateStringValue(
                    PlaybackErrorClassifier.Classify(_lastErrorKind, _lastHttpStatus)));
                if (_lastHttpStatus > 0)
                    payload.SetNamedValue("httpStatus", JsonValue.CreateNumberValue(_lastHttpStatus));
            }
            Raise("player.ended", payload);
        }
        private void Raise(string type, JsonObject payload)
        {
            payload.SetNamedValue("id", _pageId == null ? JsonValue.CreateNullValue() : JsonValue.CreateStringValue(_pageId));
            EventRaised?.Invoke(type, payload);
        }
    }
}
