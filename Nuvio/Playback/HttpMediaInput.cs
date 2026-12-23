using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Nuvio.Diagnostics;
using Windows.Web.Http;
using Windows.Web.Http.Filters;

namespace Nuvio.Playback
{
    /// <summary>
    /// Feeds VLC a stream downloaded with Windows' own HTTP stack instead of VLC's.
    /// Keeps a small pool of up to 3 active HTTP range streams so non-interleaved MP4s
    /// (whose video, audio and subtitle chunks sit at separate byte offsets) do not close
    /// and reopen an HTTPS connection on every demuxer seek.
    /// </summary>
    /// <remarks>VLC calls Open, Read, Seek and Close on its input thread, one at a time.</remarks>
    internal sealed class HttpMediaInput : MediaInput
    {
        private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) NuvioUWP-VLC";
        private const int MaxStreamSlots = 3;
        private const ulong MaxForwardSkipBytes = 64 * 1024;
        private static readonly HttpClient Client = CreateClient();

        private sealed class StreamSlot
        {
            public HttpResponseMessage Response;
            public Stream Body;
            public ulong Position;
            public bool AtEof;
            public long LastUsedTicks;
        }

        private readonly object _sync = new object();
        private CancellationTokenSource _cts;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
        private string _lastInputOp = "Idle";
        private long _lastInputOpTicks;
        private readonly IDictionary<string, string> _headers;
        private readonly byte[] _buffer = new byte[256 * 1024];
        private readonly StreamSlot[] _slots = new StreamSlot[MaxStreamSlots];
        private int _activeSlot;
        private Uri _uri;
        private ulong _position;
        private ulong _length;
        private bool _supportsRanges;
        private bool _aborted;
        private bool _retriedRead;
        private int _zeroYieldEofResumes;
        private long _lastContentRangeLogTicks;
        private bool _loggedSimpleUserAgent;
        private bool _retriedFromZeroOn416;

        private bool _dead;
        private long _deadSinceTicks;
        private long _deadReadCount;
        private long _lastSummaryTicks;
        private long _lastResumeAttemptTicks;
        private string _lastErrorKind;

        private long _seekFailCount;
        private long _seekFailSinceTicks;
        private long _lastSeekFailTicks;
        private long _lastSeekSummaryTicks;
        private string _lastSeekErrorKind;

        private long _readCount;
        private long _lastReadUtcTicks;
        private long _closeCount;

        internal long ReadCount
        {
            get { return Interlocked.Read(ref _readCount); }
        }

        internal long CloseCount
        {
            get { return Interlocked.Read(ref _closeCount); }
        }

        internal long LastReadAgeMs
        {
            get
            {
                var ticks = Interlocked.Read(ref _lastReadUtcTicks);
                if (ticks == 0)
                {
                    return -1;
                }
                return (long)(DateTime.UtcNow - new DateTime(ticks)).TotalMilliseconds;
            }
        }

        internal string LastInputOp
        {
            get { return _lastInputOp; }
        }

        internal long LastInputOpAgeMs
        {
            get
            {
                if (_lastInputOp == "Idle")
                {
                    return -1;
                }
                var ticks = Interlocked.Read(ref _lastInputOpTicks);
                if (ticks == 0)
                {
                    return -1;
                }
                return (long)(DateTime.UtcNow - new DateTime(ticks)).TotalMilliseconds;
            }
        }

        private void SetInputOp(string op)
        {
            _lastInputOp = op;
            Interlocked.Exchange(ref _lastInputOpTicks, DateTime.UtcNow.Ticks);
        }

        public HttpMediaInput(string url, IDictionary<string, string> headers)
        {
            _uri = new Uri(url);
            _headers = headers ?? new Dictionary<string, string>();
            _cts = new CancellationTokenSource();
            for (var i = 0; i < MaxStreamSlots; i++)
            {
                _slots[i] = new StreamSlot();
            }
            CanSeek = true;
        }

        /// <summary>Breaks off a pending read so VLC can stop without waiting for the network.</summary>
        public void Abort()
        {
            lock (_sync)
            {
                _aborted = true;
                if (_cts != null)
                {
                    try
                    {
                        _cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                CloseAllSlots();
            }
        }

        public override bool Open(out ulong size)
        {
            try
            {
                OpenAt(0, 0);
                Log.Write("Opened stream: " + (_length > 0 ? Math.Round(_length / 1048576.0) + " MB" : "unknown size") +
                    (_supportsRanges ? ", seekable" : ", not seekable") + ", from " + Log.DescribeUrl(_uri.AbsoluteUri));
                size = _length;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Opening the stream failed", ex);
                size = 0;
                return false;
            }
        }

        public override int Read(IntPtr buf, uint len)
        {
            Interlocked.Increment(ref _readCount);
            Interlocked.Exchange(ref _lastReadUtcTicks, DateTime.UtcNow.Ticks);
            if (_aborted)
            {
                return -1;
            }
            var resumedFromDead = false;
            long failedReadsBeforeRecovery = 0;
            var entryPos = _position;
            if (_dead)
            {
                if (TryRearm())
                {
                    resumedFromDead = true;
                    failedReadsBeforeRecovery = _deadReadCount;
                    _dead = false;
                    _retriedRead = false;
                    _zeroYieldEofResumes = 0;
                }
                else
                {
                    CountDeadRead();
                    return -1;
                }
            }
            try
            {
                var read = ReadWithEofResume(len, resumedFromDead, entryPos, failedReadsBeforeRecovery);
                _retriedRead = false;
                return read;
            }
            catch (Exception ex)
            {
                if (_aborted)
                {
                    return -1;
                }
                if (!_retriedRead && _supportsRanges && (_length == 0 || _position < _length))
                {
                    _retriedRead = true;
                    Log.Write("Stream read failed (" + ex.Message + "), resuming at " + _position);
                    try
                    {
                        OpenAt(_position, _activeSlot);
                        var read = ReadWithEofResume(len, resumedFromDead, entryPos, failedReadsBeforeRecovery);
                        _retriedRead = false;
                        return read;
                    }
                    catch (Exception retryEx)
                    {
                        if (_aborted)
                        {
                            return -1;
                        }
                        Log.Error("Resuming the stream failed", retryEx);
                        EnterDead(retryEx);
                    }
                }
                else
                {
                    if (!_dead)
                    {
                        Log.Error("Stream read failed", ex);
                        EnterDead(ex);
                    }
                    else
                    {
                        CountDeadRead();
                    }
                }
                return -1;
            }

            int ReadWithEofResume(uint length, bool recoveredFromDead, ulong recoveredEntryPos, long recoveredFailedReads)
            {
                while (true)
                {
                    var read = ReadOnce(length);
                    if (read > 0)
                    {
                        if (recoveredFromDead)
                        {
                            Log.Write("Stream read recovered at " + recoveredEntryPos + " after " + recoveredFailedReads + " failed reads");
                        }
                        return read;
                    }
                    if (_aborted)
                    {
                        return -1;
                    }
                    if (!_supportsRanges || _length == 0 || _position >= _length)
                    {
                        return 0;
                    }
                    if (_zeroYieldEofResumes >= 3)
                    {
                        Log.Write("Stream premature EOF at " + _position + " of " + _length + " from host " + _uri.Host + " persisted after 3 resumes; entering dead state");
                        EnterDead(new IOException("Premature EOF at " + _position + " of " + _length));
                        return -1;
                    }
                    var attempt = _zeroYieldEofResumes + 1;
                    Log.Write("Stream premature EOF at " + _position + " of " + _length + " from host " + _uri.Host + "; resuming (attempt " + attempt + "/3)");
                    try
                    {
                        OpenAt(_position, _activeSlot);
                    }
                    catch (Exception resumeEx)
                    {
                        if (_aborted)
                        {
                            return -1;
                        }
                        Log.Error("Resuming the stream failed", resumeEx);
                        EnterDead(resumeEx);
                        return -1;
                    }
                    _zeroYieldEofResumes = attempt;
                }
            }

            int ReadOnce(uint length)
            {
                var slot = _slots[_activeSlot];
                var body = slot.Body;
                if (body == null)
                {
                    throw new IOException("No response");
                }
                SetInputOp("Read");
                try
                {
                    var readTask = body.ReadAsync(_buffer, 0, (int)Math.Min(length, (uint)_buffer.Length), _cts.Token);
                    var read = WaitBounded(readTask, "Read", _position);
                    if (read > 0)
                    {
                        Marshal.Copy(_buffer, 0, buf, read);
                        _position += (ulong)read;
                        slot.Position = _position;
                        slot.AtEof = false;
                        slot.LastUsedTicks = DateTime.UtcNow.Ticks;
                        _zeroYieldEofResumes = 0;
                    }
                    else if (read == 0)
                    {
                        slot.AtEof = true;
                    }
                    return read;
                }
                finally
                {
                    SetInputOp("Idle");
                }
            }
        }

        public override bool Seek(ulong offset)
        {
            if (_aborted)
            {
                return false;
            }
            // Exact match on any live slot in the pool (instant switch, zero HTTP overhead).
            for (var i = 0; i < MaxStreamSlots; i++)
            {
                var slot = _slots[i];
                if (slot.Body != null && !slot.AtEof && slot.Position == offset)
                {
                    _activeSlot = i;
                    _position = offset;
                    slot.LastUsedTicks = DateTime.UtcNow.Ticks;
                    _dead = false;
                    _retriedRead = false;
                    _zeroYieldEofResumes = 0;
                    return true;
                }
            }
            // Small forward jump on an already-open slot: drain instead of reopening HTTPS.
            var bestSkipIndex = -1;
            ulong bestSkipDistance = MaxForwardSkipBytes + 1;
            for (var i = 0; i < MaxStreamSlots; i++)
            {
                var slot = _slots[i];
                if (slot.Body != null && !slot.AtEof && offset > slot.Position)
                {
                    var distance = offset - slot.Position;
                    if (distance <= MaxForwardSkipBytes && distance < bestSkipDistance)
                    {
                        bestSkipDistance = distance;
                        bestSkipIndex = i;
                    }
                }
            }
            if (bestSkipIndex >= 0 && TrySkipForwardOnSlot(bestSkipIndex, offset))
            {
                return true;
            }
            if (!_supportsRanges)
            {
                return false;
            }
            if (_length > 0 && offset > _length)
            {
                Log.Write("VLC seek clamped: requested=" + offset + " length=" + _length + " clamped=" + _length);
            }
            var targetSlot = SelectSlotForOpen();
            SetInputOp("Seek");
            try
            {
                try
                {
                    OpenAt(offset, targetSlot);
                    return true;
                }
                catch (HttpRangeNotSatisfiableException)
                {
                    if (_retriedFromZeroOn416) throw;
                    _retriedFromZeroOn416 = true;
                    Log.Write("VLC seek returned HTTP 416 at " + offset + " (length=" + _length + "); retrying from byte 0 once");
                    OpenAt(0, targetSlot);
                    return true;
                }
            }
            catch (Exception ex)
            {
                var now = DateTime.UtcNow;
                var newBout = _lastSeekFailTicks == 0 || (now - new DateTime(_lastSeekFailTicks)).TotalSeconds >= 5;
                if (newBout)
                {
                    Log.Error("Seeking the stream failed", ex);
                    _seekFailCount = 1;
                    _seekFailSinceTicks = now.Ticks;
                    _lastSeekSummaryTicks = now.Ticks;
                    _lastSeekErrorKind = ex.GetType().Name;
                }
                else
                {
                    _seekFailCount++;
                    _lastSeekErrorKind = ex.GetType().Name;
                    if ((now - new DateTime(_lastSeekSummaryTicks)).TotalSeconds >= 5)
                    {
                        _lastSeekSummaryTicks = now.Ticks;
                        Log.Write("Seeking the stream still failing at " + _position + " (" + _lastSeekErrorKind + "): " + _seekFailCount + " failed seeks suppressed since " + new DateTime(_seekFailSinceTicks).ToString("HH:mm:ss"));
                    }
                }
                _lastSeekFailTicks = now.Ticks;
                if (_slots[_activeSlot].Body != null)
                {
                    Log.Write("Seek to " + offset + " failed, keeping previous body at " + _position);
                }
                return false;
            }
            finally
            {
                SetInputOp("Idle");
            }
        }

        private bool TrySkipForwardOnSlot(int slotIndex, ulong targetOffset)
        {
            var slot = _slots[slotIndex];
            var body = slot.Body;
            if (body == null || slot.AtEof) return false;
            SetInputOp("SeekSkip");
            try
            {
                while (slot.Position < targetOffset)
                {
                    if (_aborted) return false;
                    var toRead = (int)Math.Min((ulong)_buffer.Length, targetOffset - slot.Position);
                    var readTask = body.ReadAsync(_buffer, 0, toRead, _cts.Token);
                    var read = WaitBounded(readTask, "SeekSkip", slot.Position);
                    if (read <= 0)
                    {
                        slot.AtEof = true;
                        return false;
                    }
                    slot.Position += (ulong)read;
                }
                _activeSlot = slotIndex;
                _position = targetOffset;
                slot.LastUsedTicks = DateTime.UtcNow.Ticks;
                _dead = false;
                _retriedRead = false;
                _zeroYieldEofResumes = 0;
                return true;
            }
            catch (Exception)
            {
                lock (_sync)
                {
                    CloseSlot(slot);
                }
                return false;
            }
            finally
            {
                SetInputOp("Idle");
            }
        }

        private int SelectSlotForOpen()
        {
            for (var i = 0; i < MaxStreamSlots; i++)
            {
                if (_slots[i].Body == null || _slots[i].AtEof) return i;
            }
            var lru = 0;
            for (var i = 1; i < MaxStreamSlots; i++)
            {
                if (_slots[i].LastUsedTicks < _slots[lru].LastUsedTicks) lru = i;
            }
            return lru;
        }

        public override void Close()
        {
            Interlocked.Increment(ref _closeCount);
            lock (_sync)
            {
                CloseAllSlots();
                if (_cts != null)
                {
                    _cts.Dispose();
                    _cts = null;
                }
            }
        }

        private void OpenAt(ulong offset, int targetSlot)
        {
            lock (_sync)
            {
                if (_aborted)
                {
                    throw new OperationCanceledException();
                }
            }

            SetInputOp("OpenAt");
            try
            {
                var requestHost = _uri.Host;
                var useSimpleUserAgent = UserAgentFallback.IsRemembered(requestHost);
                if (useSimpleUserAgent && !_loggedSimpleUserAgent)
                {
                    _loggedSimpleUserAgent = true;
                    Log.Write("Host " + requestHost + " rejected the previous User-Agent earlier this session; using simple User-Agent " + UserAgentFallback.SimpleUserAgent + " from the start");
                }
                var response = SendOpenRequest(offset, useSimpleUserAgent);
                if (UserAgentFallback.IsUserAgentRejection((int)response.StatusCode) &&
                    !useSimpleUserAgent &&
                    !SuppliedUserAgentIsSimple())
                {
                    var rejectedStatus = (int)response.StatusCode;
                    var rejectedFinalHost = FinalHost(response);
                    response.Dispose();
                    if (!_loggedSimpleUserAgent)
                    {
                        _loggedSimpleUserAgent = true;
                        Log.Write("VLC stream request for host " + requestHost + " returned HTTP " + rejectedStatus + "; retrying once with simple User-Agent " + UserAgentFallback.SimpleUserAgent);
                    }
                    response = SendOpenRequest(offset, true);
                    if (!UserAgentFallback.IsUserAgentRejection((int)response.StatusCode))
                    {
                        UserAgentFallback.Remember(requestHost);
                        UserAgentFallback.Remember(rejectedFinalHost);
                        UserAgentFallback.Remember(FinalHost(response));
                    }
                }
                if (!response.IsSuccessStatusCode)
                {
                    var statusCode = (int)response.StatusCode;
                    var status = statusCode + " " + response.ReasonPhrase;
                    response.Dispose();
                    if (statusCode == 416)
                    {
                        throw new HttpRangeNotSatisfiableException((long)offset, (long)_length);
                    }
                    throw new IOException("HTTP " + status);
                }

                if (response.RequestMessage != null && response.RequestMessage.RequestUri != null)
                {
                    _uri = response.RequestMessage.RequestUri;
                }
                var range = response.Content.Headers.ContentRange;
                if (range != null || response.StatusCode == HttpStatusCode.PartialContent)
                {
                    ulong? rangeFrom = range == null ? null : range.FirstBytePosition;
                    ulong? rangeTo = range == null ? null : range.LastBytePosition;
                    ulong? rangeLength = range == null ? null : range.Length;
                    var rangeMismatch = !rangeFrom.HasValue || rangeFrom.Value != offset ||
                        !rangeTo.HasValue ||
                        (response.StatusCode == HttpStatusCode.PartialContent && !rangeLength.HasValue);
                    var nowTicks = DateTime.UtcNow.Ticks;
                    if (rangeMismatch ||
                        _lastContentRangeLogTicks == 0 ||
                        (nowTicks - _lastContentRangeLogTicks) >= TimeSpan.FromSeconds(30).Ticks)
                    {
                        _lastContentRangeLogTicks = nowTicks;
                        Log.Write((rangeMismatch ? "Content-Range mismatch" : "Content-Range") +
                            " from host " + _uri.Host + ": requested=" + offset +
                            " from=" + (rangeFrom.HasValue ? rangeFrom.Value.ToString() : "none") +
                            " to=" + (rangeTo.HasValue ? rangeTo.Value.ToString() : "none") +
                            " length=" + (rangeLength.HasValue ? rangeLength.Value.ToString() : "none"));
                    }
                }
                if (response.StatusCode == HttpStatusCode.PartialContent && range != null && range.Length.HasValue)
                {
                    _length = range.Length.Value;
                    _supportsRanges = true;
                }
                else
                {
                    if (offset > 0)
                    {
                        response.Dispose();
                        throw new IOException("The server doesn't support seeking");
                    }
                    _length = response.Content.Headers.ContentLength ?? 0;
                    _supportsRanges = false;
                }

                Stream body;
                try
                {
                    body = WaitBounded(response.Content.ReadAsInputStreamAsync().AsTask(_cts.Token), "OpenAt", offset).AsStreamForRead(0);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
                lock (_sync)
                {
                    if (_aborted)
                    {
                        body.Dispose();
                        response.Dispose();
                        throw new OperationCanceledException();
                    }
                    var slot = _slots[targetSlot];
                    CloseSlot(slot);
                    slot.Response = response;
                    slot.Body = body;
                    slot.Position = offset;
                    slot.AtEof = false;
                    slot.LastUsedTicks = DateTime.UtcNow.Ticks;
                    _activeSlot = targetSlot;
                    _position = offset;
                    _dead = false;
                    _retriedRead = false;
                    _zeroYieldEofResumes = 0;
                }
            }
            finally
            {
                SetInputOp("Idle");
            }
        }

        private HttpResponseMessage SendOpenRequest(ulong offset, bool useSimpleUserAgent)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, _uri);
            request.Headers.TryAppendWithoutValidation("Range", "bytes=" + offset + "-");
            var hasUserAgent = false;
            foreach (var header in _headers)
            {
                if (string.IsNullOrWhiteSpace(header.Key) || header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    hasUserAgent = true;
                    if (useSimpleUserAgent)
                    {
                        continue;
                    }
                }
                request.Headers.TryAppendWithoutValidation(header.Key, header.Value ?? string.Empty);
            }
            if (useSimpleUserAgent)
            {
                request.Headers.TryAppendWithoutValidation("User-Agent", UserAgentFallback.SimpleUserAgent);
            }
            else if (!hasUserAgent)
            {
                request.Headers.TryAppendWithoutValidation("User-Agent", DefaultUserAgent);
            }
            var sendTask = Client.SendRequestAsync(request, HttpCompletionOption.ResponseHeadersRead).AsTask(_cts.Token);
            return WaitBounded(sendTask, "OpenAt", offset);
        }

        private bool SuppliedUserAgentIsSimple()
        {
            foreach (var header in _headers)
            {
                if (header.Key != null &&
                    header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(header.Value, UserAgentFallback.SimpleUserAgent, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private static string FinalHost(HttpResponseMessage response)
        {
            var requestUri = response.RequestMessage == null ? null : response.RequestMessage.RequestUri;
            return requestUri == null ? null : requestUri.Host;
        }

        private static void CloseSlot(StreamSlot slot)
        {
            if (slot == null) return;
            try { slot.Body?.Dispose(); } catch { }
            slot.Body = null;
            try { slot.Response?.Dispose(); } catch { }
            slot.Response = null;
            slot.AtEof = false;
        }

        private void CloseAllSlots()
        {
            for (var i = 0; i < MaxStreamSlots; i++)
            {
                CloseSlot(_slots[i]);
            }
        }

        private T WaitBounded<T>(Task<T> task, string op, ulong position)
        {
            var cts = _cts;
            Task bound;
            try
            {
                bound = cts == null
                    ? Task.Delay(RequestTimeout)
                    : Task.Delay(RequestTimeout, cts.Token);
            }
            catch (ObjectDisposedException)
            {
                cts = null;
                bound = Task.Delay(RequestTimeout);
            }
            var completed = Task.WhenAny(task, bound).GetAwaiter().GetResult();
            if (!ReferenceEquals(completed, task))
            {
                DisposeLateResult(task);
                var abortRequested = false;
                if (cts != null)
                {
                    try
                    {
                        abortRequested = cts.IsCancellationRequested;
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
                if (abortRequested)
                {
                    Log.Write("HTTP request cancelled (op=" + op + ")");
                    throw new OperationCanceledException();
                }
                throw new IOException("HTTP request timed out (op=" + op + " at " + position + ")");
            }
            if (task.IsCanceled)
            {
                if (_aborted)
                {
                    Log.Write("HTTP request cancelled (op=" + op + ")");
                }
                throw new OperationCanceledException();
            }
            return task.GetAwaiter().GetResult();
        }

        private static void DisposeLateResult<T>(Task<T> task)
        {
            var ignored = task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                {
                    var disposable = t.Result as IDisposable;
                    if (disposable != null)
                    {
                        disposable.Dispose();
                    }
                }
            }, TaskScheduler.Default);
        }

        private void EnterDead(Exception ex)
        {
            var now = DateTime.UtcNow;
            _dead = true;
            _deadSinceTicks = now.Ticks;
            _deadReadCount = 0;
            _lastSummaryTicks = now.Ticks;
            _lastResumeAttemptTicks = now.Ticks;
            _lastErrorKind = ex.GetType().Name;
            Log.Write("Stream read dead at " + _position + " (" + _lastErrorKind + "), silent -1 until recovery; reads=0");
        }

        private void CountDeadRead()
        {
            _deadReadCount++;
            var now = DateTime.UtcNow;
            if ((now - new DateTime(_lastSummaryTicks)).TotalSeconds >= 5)
            {
                _lastSummaryTicks = now.Ticks;
                Log.Write("Stream read still dead at " + _position + ": " + _deadReadCount + " failed reads suppressed since " + new DateTime(_deadSinceTicks).ToString("HH:mm:ss"));
            }
        }

        private bool TryRearm()
        {
            var now = DateTime.UtcNow;
            if ((now - new DateTime(_lastResumeAttemptTicks)).TotalSeconds < 5)
            {
                return false;
            }
            _lastResumeAttemptTicks = now.Ticks;
            return true;
        }

        private static HttpClient CreateClient()
        {
            var filter = new HttpBaseProtocolFilter { AllowAutoRedirect = true, AutomaticDecompression = false };
            filter.CacheControl.ReadBehavior = HttpCacheReadBehavior.NoCache;
            filter.CacheControl.WriteBehavior = HttpCacheWriteBehavior.NoCache;
            return new HttpClient(filter);
        }
    }
}
