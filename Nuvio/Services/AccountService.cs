using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nuvio.Core;
using Nuvio.Diagnostics;
using Nuvio.Models;
using Windows.Data.Json;
using Windows.System.Profile;

namespace Nuvio.Services
{
    internal sealed class NuvioServerConfig
    {
        public string BackendUrl { get; set; }
        public string PublishableKey { get; set; }
        public bool EmailPasswordAuth { get; set; } = true;
        public bool TvLogin { get; set; } = true;
        public string LinkUrl { get; set; }
        public string Name { get; set; }
        public bool Official { get; set; }
    }

    internal sealed class AccountSession
    {
        public string AccessToken { get; set; }
        public string RefreshToken { get; set; }
        public long ExpiresAt { get; set; }
        public string UserId { get; set; }
        public string UserEmail { get; set; }
    }

    internal sealed class NuvioProfile
    {
        public int ProfileIndex { get; set; }
        public string Name { get; set; }
        public string AvatarColorHex { get; set; }
        public bool PinEnabled { get; set; }
        public bool UsesPrimaryAddons { get; set; }

        public string DisplayName
        {
            get { return string.IsNullOrWhiteSpace(Name) ? "Profile " + ProfileIndex : Name; }
        }
    }

    internal sealed class TvLoginCode
    {
        public string Code { get; set; }
        public string Url { get; set; }
        public string LinkUrl { get; set; }
    }

    internal sealed class PinVerifyResult
    {
        public bool Unlocked { get; set; }
        public string Message { get; set; }
        public int RetryAfterSeconds { get; set; }
    }

    internal sealed class StremioImportSummary
    {
        public int Addons { get; set; }
        public int Library { get; set; }
        public int Progress { get; set; }
    }

    /// <summary>
    /// Nuvio account sign-in (TV code + email/password), profiles, bidirectional sync
    /// and Stremio import. Ported from web/js/services/account.js and stremio.js.
    /// </summary>
    internal sealed class AccountService
    {
        private const string OfficialBackendUrl = "https://api.nuvio.tv";
        private const string OfficialPublishableKey = "sb_publishable_1Clq8rlTVACkdcZuqr6_AD__xUUC_EN";
        private const string OfficialLinkUrl = "https://nuvio.tv/link";

        private const string ServerFile = "server.json";
        private const string SessionFile = "session.json";
        private const string ProfilesFile = "profiles.json";
        private const string CursorsProfileName = "syncCursors";
        private const string LastSyncSettingKey = "lastSync";

        private const int PushDebounceMs = 1500;
        private const long ProgressPushIntervalMs = 60 * 1000;
        private const int PullIntervalMs = 15 * 60 * 1000;
        private const int MaxBackoffMs = 30 * 1000;
        private const int PageSize = 500;

        private static readonly bool IsXbox = AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Xbox";

        private readonly LocalStore _store;
        private readonly StremioService _stremio;
        private readonly LibraryService _library;
        private readonly ProgressService _progress;
        private readonly Windows.UI.Core.CoreDispatcher _dispatcher;

        private readonly object _syncLock = new object();
        private readonly SemaphoreSlim _refreshLock = new SemaphoreSlim(1, 1);
        private readonly Random _rng = new Random();

        private NuvioServerConfig _customServer;
        private AccountSession _session;
        private List<NuvioProfile> _profiles = new List<NuvioProfile>();
        private bool _initialized;
        private bool _applyingRemote;
        private long _cooldownUntilMs;
        private long _lastProgressPushMs;

        private bool _pendingAddons;
        private readonly Dictionary<string, LibraryItem> _pendingLibrary = new Dictionary<string, LibraryItem>();
        private readonly Dictionary<string, KeyValuePair<string, string>> _pendingLibraryDeletes = new Dictionary<string, KeyValuePair<string, string>>();
        private readonly Dictionary<string, ProgressEntry> _pendingProgress = new Dictionary<string, ProgressEntry>();
        private readonly HashSet<string> _pendingProgressDeletes = new HashSet<string>();
        private readonly Dictionary<string, JsonObject> _pendingWatched = new Dictionary<string, JsonObject>();
        private readonly Dictionary<string, JsonObject> _pendingWatchedDeletes = new Dictionary<string, JsonObject>();

        private Timer _pushTimer;
        private Timer _progressTimer;
        private Timer _retryTimer;
        private Timer _pullTimer;

        public event EventHandler AccountChanged;

        public AccountService(LocalStore store, StremioService stremio, LibraryService library, ProgressService progress)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _stremio = stremio ?? throw new ArgumentNullException(nameof(stremio));
            _library = library ?? throw new ArgumentNullException(nameof(library));
            _progress = progress ?? throw new ArgumentNullException(nameof(progress));
            _dispatcher = Windows.UI.Xaml.Window.Current != null ? Windows.UI.Xaml.Window.Current.Dispatcher : null;
        }

        public static NuvioServerConfig OfficialServer()
        {
            return new NuvioServerConfig
            {
                BackendUrl = OfficialBackendUrl,
                PublishableKey = OfficialPublishableKey,
                EmailPasswordAuth = true,
                TvLogin = true,
                LinkUrl = OfficialLinkUrl,
                Name = "Nuvio",
                Official = true,
            };
        }

        public NuvioServerConfig CurrentServer { get { return _customServer ?? OfficialServer(); } }
        public AccountSession Session { get { return _session; } }
        public bool IsSignedIn { get { return CurrentServer != null && _session != null && !string.IsNullOrEmpty(_session.AccessToken); } }
        public int ActiveProfileIndex { get { return _store.ActiveProfile; } }
        public long LastSyncMs { get { return _store.GetSetting<long>(LastSyncSettingKey, 0L); } }

        public IReadOnlyList<NuvioProfile> CachedProfiles
        {
            get { return _profiles.ToList().AsReadOnly(); }
        }

        // ---------- Init ----------

        public async Task InitAsync()
        {
            if (_initialized) return;
            _initialized = true;
            await LoadStateAsync().ConfigureAwait(false);
            SubscribeLocalChanges();
            if (IsSignedIn)
            {
                StartBackgroundSync();
                try
                {
                    await PullAllAsync(false).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error("Initial account sync pull failed", ex);
                }
            }
        }

        private async Task LoadStateAsync()
        {
            var serverObj = JsonHelpers.GetObject(await _store.ReadJsonFileAsync(ServerFile).ConfigureAwait(false));
            if (serverObj != null)
            {
                var url = JsonHelpers.GetString(serverObj, "backendUrl");
                var key = JsonHelpers.GetString(serverObj, "publishableKey");
                if (!string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(key))
                {
                    _customServer = new NuvioServerConfig
                    {
                        BackendUrl = url,
                        PublishableKey = key,
                        EmailPasswordAuth = JsonHelpers.GetBool(serverObj, "emailPasswordAuth") ?? true,
                        TvLogin = JsonHelpers.GetBool(serverObj, "tvLogin") ?? true,
                        LinkUrl = JsonHelpers.GetString(serverObj, "linkUrl") ?? OfficialLinkUrl,
                        Name = JsonHelpers.GetString(serverObj, "name") ?? HostOf(url),
                        Official = JsonHelpers.GetBool(serverObj, "official") ?? false,
                    };
                }
            }

            var sessionObj = JsonHelpers.GetObject(await _store.ReadJsonFileAsync(SessionFile).ConfigureAwait(false));
            if (sessionObj != null)
            {
                var access = JsonHelpers.GetString(sessionObj, "accessToken");
                var refresh = JsonHelpers.GetString(sessionObj, "refreshToken");
                if (!string.IsNullOrEmpty(access) || !string.IsNullOrEmpty(refresh))
                {
                    _session = new AccountSession
                    {
                        AccessToken = access,
                        RefreshToken = refresh,
                        ExpiresAt = JsonHelpers.GetLong(sessionObj, "expiresAt") ?? 0,
                        UserId = JsonHelpers.GetString(sessionObj, "userId"),
                        UserEmail = JsonHelpers.GetString(sessionObj, "userEmail"),
                    };
                }
            }

            var profilesVal = await _store.ReadJsonFileAsync(ProfilesFile).ConfigureAwait(false);
            if (profilesVal != null && profilesVal.ValueType == JsonValueType.Array)
            {
                _profiles = ParseProfiles(profilesVal.GetArray());
            }
            RaiseAccountChanged();
        }

        // ---------- Server ----------

        public async Task SetServerAsync(NuvioServerConfig server)
        {
            _customServer = server;
            if (server == null)
            {
                await _store.WriteJsonFileAsync(ServerFile, null).ConfigureAwait(false);
            }
            else
            {
                var obj = new JsonObject();
                obj.SetNamedValue("backendUrl", JsonHelpers.CreateString(server.BackendUrl));
                obj.SetNamedValue("publishableKey", JsonHelpers.CreateString(server.PublishableKey));
                obj.SetNamedValue("emailPasswordAuth", JsonHelpers.CreateBool(server.EmailPasswordAuth));
                obj.SetNamedValue("tvLogin", JsonHelpers.CreateBool(server.TvLogin));
                obj.SetNamedValue("linkUrl", JsonHelpers.CreateString(server.LinkUrl));
                obj.SetNamedValue("name", JsonHelpers.CreateString(server.Name));
                obj.SetNamedValue("official", JsonHelpers.CreateBool(server.Official));
                await _store.WriteJsonFileAsync(ServerFile, obj).ConfigureAwait(false);
            }
            RaiseAccountChanged();
        }

        public async Task<NuvioServerConfig> DiscoverServerAsync(string address)
        {
            var normalized = NormalizeUrl(address);
            var baseUrl = Regex.Replace(normalized, @"/\.well-known/nuvio$", string.Empty, RegexOptions.IgnoreCase);
            var docVal = await HttpService.RequestJsonAsync(baseUrl + "/.well-known/nuvio", "GET", null, 15000).ConfigureAwait(false);
            var doc = JsonHelpers.GetObject(docVal);
            var version = JsonHelpers.GetInt(doc, "version");
            var service = JsonHelpers.GetString(doc, "service");
            if (doc == null || version != 1 || !string.Equals(service, "nuvio", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("That address is not a Nuvio server.");
            }
            var backendUrl = JsonHelpers.GetString(doc, "backend_url");
            var publishableKey = JsonHelpers.GetString(doc, "publishable_key");
            if (string.IsNullOrEmpty(backendUrl) || string.IsNullOrEmpty(publishableKey))
            {
                throw new InvalidOperationException("The server did not say how to connect to it.");
            }
            var caps = JsonHelpers.GetObject(doc, "capabilities");
            return new NuvioServerConfig
            {
                BackendUrl = NormalizeUrl(backendUrl),
                PublishableKey = publishableKey.Trim(),
                EmailPasswordAuth = JsonHelpers.GetBool(caps, "email_password_auth") ?? false,
                TvLogin = JsonHelpers.GetBool(caps, "tv_login") ?? false,
                LinkUrl = baseUrl + "/link",
                Name = HostOf(baseUrl),
                Official = false,
            };
        }

        public static NuvioServerConfig ManualServer(string url, string key)
        {
            var backendUrl = NormalizeUrl(url);
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Enter the publishable key.");
            var host = HostOf(backendUrl);
            var officialHost = Regex.IsMatch(host, @"(^|\.)nuvio\.tv$|nuvioapp\.space$", RegexOptions.IgnoreCase);
            return new NuvioServerConfig
            {
                BackendUrl = backendUrl,
                PublishableKey = key.Trim(),
                EmailPasswordAuth = true,
                TvLogin = true,
                LinkUrl = officialHost ? OfficialLinkUrl : backendUrl + "/link",
                Name = host,
                Official = false,
            };
        }

        private static string NormalizeUrl(string value)
        {
            var url = (value ?? string.Empty).Trim();
            if (url.Length == 0) throw new InvalidOperationException("Enter the server address.");
            if (!Regex.IsMatch(url, @"^https?://", RegexOptions.IgnoreCase)) url = "https://" + url;
            Uri parsed;
            if (!Uri.TryCreate(url, UriKind.Absolute, out parsed)) throw new InvalidOperationException("Invalid server URL.");
            return (parsed.GetLeftPart(UriPartial.Authority) + parsed.AbsolutePath).TrimEnd('/');
        }

        private static string HostOf(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : url;
        }

        // ---------- Auth ----------

        public async Task SignInWithEmailAsync(string email, string password)
        {
            var server = CurrentServer;
            if (server == null) throw new InvalidOperationException("No Nuvio server is set up.");
            var body = new JsonObject();
            body.SetNamedValue("email", JsonHelpers.CreateString((email ?? string.Empty).Trim()));
            body.SetNamedValue("password", JsonHelpers.CreateString(password ?? string.Empty));
            var data = await BackendAsync(() => HttpService.RequestJsonAsync(
                server.BackendUrl + "/auth/v1/token?grant_type=password",
                "POST",
                body.Stringify(),
                20000,
                Headers(null))).ConfigureAwait(false);
            await SaveSessionAsync(JsonHelpers.GetObject(data)).ConfigureAwait(false);
            await AfterSignInAsync().ConfigureAwait(false);
        }

        public async Task SignInWithCodeAsync(Action<TvLoginCode> onCode, CancellationToken cancellationToken)
        {
            var server = CurrentServer;
            if (server == null) throw new InvalidOperationException("No Nuvio server is set up.");
            var nonce = Guid.NewGuid().ToString();
            var deviceName = IsXbox ? "Xbox" : "Windows";
            var linkUrl = string.IsNullOrEmpty(server.LinkUrl) ? OfficialLinkUrl : server.LinkUrl;

            var startParams = new JsonObject();
            startParams.SetNamedValue("p_device_nonce", JsonHelpers.CreateString(nonce));
            startParams.SetNamedValue("p_redirect_base_url", JsonHelpers.CreateString(linkUrl));
            startParams.SetNamedValue("p_device_name", JsonHelpers.CreateString("Nuvio UWP (" + deviceName + ")"));
            startParams.SetNamedValue("p_device_type", JsonHelpers.CreateString("tv"));

            var startedVal = await RpcAsync("start_device_login_session", startParams, true).ConfigureAwait(false);
            var started = FirstArrayObject(startedVal);
            var deviceCode = JsonHelpers.GetString(started, "device_code");
            var rawUserCode = JsonHelpers.GetString(started, "user_code");
            if (string.IsNullOrEmpty(deviceCode) || string.IsNullOrEmpty(rawUserCode))
            {
                throw new InvalidOperationException("Could not start sign-in.");
            }

            var clean = Regex.Replace(rawUserCode.ToUpperInvariant(), @"[^A-Z0-9]", string.Empty);
            if (clean.Length > 6) clean = clean.Substring(0, 6);
            var formattedCode = clean.Length > 3 ? clean.Substring(0, 3) + "-" + clean.Substring(3) : clean;
            var verifyUrl = JsonHelpers.GetString(started, "verification_uri_complete") ?? linkUrl;
            if (onCode != null)
            {
                onCode(new TvLoginCode { Code = formattedCode, Url = verifyUrl, LinkUrl = linkUrl });
            }

            var pollSeconds = JsonHelpers.GetInt(started, "poll_interval_seconds") ?? 3;
            pollSeconds = Math.Min(10, Math.Max(2, pollSeconds));
            var intervalMs = pollSeconds * 1000;

            for (var attempt = 0; attempt < 120; attempt++)
            {
                await Task.Delay(intervalMs, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                string status = string.Empty;
                try
                {
                    var pollParams = new JsonObject();
                    pollParams.SetNamedValue("p_code", JsonHelpers.CreateString(deviceCode));
                    pollParams.SetNamedValue("p_device_nonce", JsonHelpers.CreateString(nonce));
                    var pollVal = await RpcAsync("poll_tv_login_session", pollParams, true).ConfigureAwait(false);
                    status = (JsonHelpers.GetString(FirstArrayObject(pollVal), "status") ?? string.Empty).ToLowerInvariant();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    continue;
                }

                if (status == "pending") continue;
                if (status != "approved") throw new InvalidOperationException("This code expired. Try again.");

                var exchangeBody = new JsonObject();
                exchangeBody.SetNamedValue("code", JsonHelpers.CreateString(deviceCode));
                exchangeBody.SetNamedValue("device_nonce", JsonHelpers.CreateString(nonce));
                var data = await BackendAsync(() => HttpService.RequestJsonAsync(
                    server.BackendUrl + "/functions/v1/tv-logins-exchange",
                    "POST",
                    exchangeBody.Stringify(),
                    20000,
                    Headers(null))).ConfigureAwait(false);
                await SaveSessionAsync(JsonHelpers.GetObject(data)).ConfigureAwait(false);
                await AfterSignInAsync().ConfigureAwait(false);
                return;
            }
            throw new InvalidOperationException("This code expired. Try again.");
        }

        public async Task SignOutAsync()
        {
            var server = CurrentServer;
            var session = _session;
            if (server != null && session != null && !string.IsNullOrEmpty(session.AccessToken))
            {
                try
                {
                    await HttpService.RequestJsonAsync(server.BackendUrl + "/auth/v1/logout", "POST", null, 10000, Headers(session.AccessToken)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort server logout.
                }
            }
            StopBackgroundSync();
            _session = null;
            _profiles = new List<NuvioProfile>();
            await _store.WriteJsonFileAsync(SessionFile, null).ConfigureAwait(false);
            await _store.WriteJsonFileAsync(ProfilesFile, null).ConfigureAwait(false);
            await _store.WriteProfileJsonAsync(CursorsProfileName, null).ConfigureAwait(false);
            _store.SetSetting(LastSyncSettingKey, null);
            RaiseAccountChanged();
        }

        private async Task SaveSessionAsync(JsonObject data)
        {
            if (data == null) throw new InvalidOperationException("Invalid sign-in response.");
            var access = JsonHelpers.GetString(data, "access_token");
            if (string.IsNullOrEmpty(access)) throw new InvalidOperationException("Sign-in response missing access token.");
            var refresh = JsonHelpers.GetString(data, "refresh_token") ?? (_session != null ? _session.RefreshToken : null);
            var expiresIn = JsonHelpers.GetLong(data, "expires_in") ?? 3600;
            var user = JsonHelpers.GetObject(data, "user");
            var userId = user != null ? JsonHelpers.GetString(user, "id") : (_session != null ? _session.UserId : null);
            var userEmail = user != null ? JsonHelpers.GetString(user, "email") : (_session != null ? _session.UserEmail : null);

            _session = new AccountSession
            {
                AccessToken = access,
                RefreshToken = refresh,
                ExpiresAt = NowMs() + expiresIn * 1000,
                UserId = userId,
                UserEmail = userEmail,
            };

            var obj = new JsonObject();
            obj.SetNamedValue("accessToken", JsonHelpers.CreateString(_session.AccessToken));
            obj.SetNamedValue("refreshToken", JsonHelpers.CreateString(_session.RefreshToken));
            obj.SetNamedValue("expiresAt", JsonHelpers.CreateNumber(_session.ExpiresAt));
            obj.SetNamedValue("userId", JsonHelpers.CreateString(_session.UserId));
            obj.SetNamedValue("userEmail", JsonHelpers.CreateString(_session.UserEmail));
            await _store.WriteJsonFileAsync(SessionFile, obj).ConfigureAwait(false);
            RaiseAccountChanged();
        }

        private async Task<string> AccessTokenAsync()
        {
            var session = _session;
            if (session == null) throw new InvalidOperationException("Not signed in");
            if (session.ExpiresAt - NowMs() > 60000) return session.AccessToken;

            await _refreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                session = _session;
                if (session == null) throw new InvalidOperationException("Not signed in");
                if (session.ExpiresAt - NowMs() > 60000) return session.AccessToken;
                var server = CurrentServer;
                var body = new JsonObject();
                body.SetNamedValue("refresh_token", JsonHelpers.CreateString(session.RefreshToken));
                try
                {
                    var data = await BackendAsync(() => HttpService.RequestJsonAsync(
                        server.BackendUrl + "/auth/v1/token?grant_type=refresh_token",
                        "POST",
                        body.Stringify(),
                        20000,
                        Headers(null))).ConfigureAwait(false);
                    await SaveSessionAsync(JsonHelpers.GetObject(data)).ConfigureAwait(false);
                    return _session.AccessToken;
                }
                catch (HttpError ex)
                {
                    if (ex.Status >= 400 && ex.Status < 500 && ex.Status != 429)
                    {
                        _session = null;
                        await _store.WriteJsonFileAsync(SessionFile, null).ConfigureAwait(false);
                        RaiseAccountChanged();
                    }
                    throw;
                }
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private Dictionary<string, string> Headers(string token)
        {
            var server = CurrentServer;
            var bearer = string.IsNullOrEmpty(token) ? server.PublishableKey : token;
            return new Dictionary<string, string>
            {
                { "apikey", server.PublishableKey },
                { "Authorization", "Bearer " + bearer },
                { "X-Client-Info", "nuvio-uwp/2.0" },
            };
        }

        private async Task<T> BackendAsync<T>(Func<Task<T>> request)
        {
            for (var attempt = 0; ; attempt++)
            {
                var wait = _cooldownUntilMs - NowMs();
                if (wait > 0) await Task.Delay((int)Math.Min(wait, int.MaxValue)).ConfigureAwait(false);
                try
                {
                    return await request().ConfigureAwait(false);
                }
                catch (HttpError ex)
                {
                    var limited = ex.Status == 429 || (ex.Status == 503 && ex.RetryAfterSeconds.HasValue);
                    if (!limited || attempt >= 2) throw;
                    var delayMs = ex.RetryAfterSeconds.HasValue
                        ? (long)(ex.RetryAfterSeconds.Value * 1000)
                        : Math.Min(MaxBackoffMs, 1000L * (1 << attempt));
                    var jitter = _rng.Next(0, 1000);
                    _cooldownUntilMs = Math.Max(_cooldownUntilMs, NowMs() + delayMs + jitter);
                }
            }
        }

        private async Task<JsonValue> RpcAsync(string name, JsonObject parameters = null, bool anonymous = false)
        {
            var server = CurrentServer;
            if (server == null) throw new InvalidOperationException("No Nuvio server is set up.");
            var token = anonymous ? null : await AccessTokenAsync().ConfigureAwait(false);
            var body = (parameters ?? new JsonObject()).Stringify();
            return await BackendAsync(() => HttpService.RequestJsonAsync(
                server.BackendUrl + "/rest/v1/rpc/" + name,
                "POST",
                body,
                20000,
                Headers(token))).ConfigureAwait(false);
        }

        private async Task<JsonValue> SelectAsync(string table, string query)
        {
            var server = CurrentServer;
            var token = await AccessTokenAsync().ConfigureAwait(false);
            return await BackendAsync(() => HttpService.RequestJsonAsync(
                server.BackendUrl + "/rest/v1/" + table + "?" + query,
                "GET",
                null,
                20000,
                Headers(token))).ConfigureAwait(false);
        }

        // ---------- Profiles ----------

        public async Task<IReadOnlyList<NuvioProfile>> PullProfilesAsync()
        {
            var val = await RpcAsync("sync_pull_profiles").ConfigureAwait(false);
            var array = val != null && val.ValueType == JsonValueType.Array ? val.GetArray() : new JsonArray();
            _profiles = ParseProfiles(array);
            await _store.WriteJsonFileAsync(ProfilesFile, array).ConfigureAwait(false);
            RaiseAccountChanged();
            return CachedProfiles;
        }

        public async Task<PinVerifyResult> VerifyProfilePinAsync(int profileIndex, string pin)
        {
            var p = new JsonObject();
            p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profileIndex));
            p.SetNamedValue("p_pin", JsonHelpers.CreateString(pin ?? string.Empty));
            var val = await RpcAsync("verify_profile_pin", p).ConfigureAwait(false);
            var first = FirstArrayObject(val);
            return new PinVerifyResult
            {
                Unlocked = JsonHelpers.GetBool(first, "unlocked") ?? false,
                Message = JsonHelpers.GetString(first, "message"),
                RetryAfterSeconds = JsonHelpers.GetInt(first, "retry_after_seconds") ?? 0,
            };
        }

        public async Task SwitchProfileAsync(int profileIndex)
        {
            _store.SetActiveProfile(profileIndex);
            _stremio.ReloadAddons();
            _library.ReloadLibrary();
            _progress.ReloadProgress();
            RaiseAccountChanged();
            if (IsSignedIn)
            {
                try
                {
                    await PullAllAsync(true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log.Error("Profile switch sync failed", ex);
                }
            }
        }

        private int AddonsProfileIndex()
        {
            var index = ActiveProfileIndex;
            var profile = _profiles.FirstOrDefault(p => p.ProfileIndex == index);
            return profile != null && profile.UsesPrimaryAddons ? 1 : index;
        }

        private static List<NuvioProfile> ParseProfiles(JsonArray array)
        {
            var list = new List<NuvioProfile>();
            foreach (var item in array)
            {
                var obj = JsonHelpers.GetObject(item);
                if (obj == null) continue;
                list.Add(new NuvioProfile
                {
                    ProfileIndex = JsonHelpers.GetInt(obj, "profile_index") ?? 1,
                    Name = JsonHelpers.GetString(obj, "name"),
                    AvatarColorHex = JsonHelpers.GetString(obj, "avatar_color_hex"),
                    PinEnabled = JsonHelpers.GetBool(obj, "pin_enabled") ?? false,
                    UsesPrimaryAddons = JsonHelpers.GetBool(obj, "uses_primary_addons") ?? false,
                });
            }
            list.Sort((a, b) => a.ProfileIndex.CompareTo(b.ProfileIndex));
            return list;
        }

        // ---------- Sync (Pull) ----------

        private async Task AfterSignInAsync()
        {
            try { await PullProfilesAsync().ConfigureAwait(false); }
            catch (Exception ex) { Log.Error("Pulling profiles failed", ex); }
            await PullAllAsync(true).ConfigureAwait(false);
            StartBackgroundSync();
        }

        public async Task PullAllAsync(bool full = false)
        {
            if (!IsSignedIn) return;
            var profile = ActiveProfileIndex;
            var cursors = await ReadCursorsAsync().ConfigureAwait(false);

            JsonArray addonRows = null;
            try
            {
                var addonsVal = await SelectAsync("addons", "select=url,name,enabled,sort_order&profile_id=eq." + AddonsProfileIndex() + "&order=sort_order.asc").ConfigureAwait(false);
                if (addonsVal != null && addonsVal.ValueType == JsonValueType.Array) addonRows = addonsVal.GetArray();
            }
            catch (Exception ex)
            {
                Log.Error("Pulling account addons failed", ex);
            }

            _applyingRemote = true;
            try
            {
                if (addonRows != null && addonRows.Count > 0)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var entries = new List<KeyValuePair<string, bool>>();
                    foreach (var rowVal in addonRows)
                    {
                        var row = JsonHelpers.GetObject(rowVal);
                        var url = JsonHelpers.GetString(row, "url");
                        if (string.IsNullOrEmpty(url) || !seen.Add(url)) continue;
                        var enabled = JsonHelpers.GetBool(row, "enabled") ?? true;
                        entries.Add(new KeyValuePair<string, bool>(url, enabled));
                    }
                    if (entries.Count > 0 && !AddonsMatch(_stremio.ListAddons(), entries))
                    {
                        await _stremio.ReplaceAddonsAsync(entries).ConfigureAwait(false);
                    }
                }

                await PullCollectionAsync("library", profile, full, cursors,
                    "sync_get_library_delta_cursor", "sync_pull_library_delta",
                    PullLibrarySnapshotAsync, ApplyLibrarySnapshot, ApplyLibraryDelta).ConfigureAwait(false);

                await PullCollectionAsync("progress", profile, full, cursors,
                    "sync_get_watch_progress_delta_cursor", "sync_pull_watch_progress_delta",
                    PullProgressSnapshotAsync, ApplyProgressSnapshot, ApplyProgressDelta).ConfigureAwait(false);

                await PullCollectionAsync("watched", profile, full, cursors,
                    "sync_get_watched_items_delta_cursor", "sync_pull_watched_items_delta",
                    PullWatchedSnapshotAsync, ApplyWatchedSnapshot, ApplyWatchedDelta).ConfigureAwait(false);
            }
            finally
            {
                _applyingRemote = false;
            }

            await WriteCursorsAsync(cursors).ConfigureAwait(false);
            _store.SetSetting(LastSyncSettingKey, NowMs());
            RaiseAccountChanged();
        }

        private async Task PullCollectionAsync(
            string name,
            int profile,
            bool full,
            Dictionary<string, long> cursors,
            string cursorRpc,
            string deltaRpc,
            Func<int, Task<List<JsonObject>>> snapshotFn,
            Func<List<JsonObject>, Task> applySnapshot,
            Func<List<JsonObject>, List<JsonObject>, Task> applyDelta)
        {
            try
            {
                long existingCursor;
                if (full || !cursors.TryGetValue(name, out existingCursor))
                {
                    cursors[name] = await PullSnapshotAsync(profile, cursorRpc, snapshotFn, applySnapshot).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        cursors[name] = await PullDeltaAsync(profile, deltaRpc, existingCursor, applyDelta).ConfigureAwait(false);
                    }
                    catch (HttpError ex)
                    {
                        if (ex.Status == 429) throw;
                        Log.Error("Delta sync for " + name + " failed; falling back to snapshot", ex);
                        cursors[name] = await PullSnapshotAsync(profile, cursorRpc, snapshotFn, applySnapshot).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Delta sync for " + name + " failed; falling back to snapshot", ex);
                        cursors[name] = await PullSnapshotAsync(profile, cursorRpc, snapshotFn, applySnapshot).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Syncing " + name + " failed", ex);
            }
        }

        private async Task<long> PullSnapshotAsync(
            int profile,
            string cursorRpc,
            Func<int, Task<List<JsonObject>>> snapshotFn,
            Func<List<JsonObject>, Task> applySnapshot)
        {
            var p = new JsonObject();
            p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
            var cursorVal = await RpcAsync(cursorRpc, p).ConfigureAwait(false);
            var cursor = JsonHelpers.GetLong(cursorVal) ?? 0;
            var rows = await snapshotFn(profile).ConfigureAwait(false);
            await applySnapshot(rows).ConfigureAwait(false);
            return cursor;
        }

        private async Task<long> PullDeltaAsync(
            int profile,
            string deltaRpc,
            long since,
            Func<List<JsonObject>, List<JsonObject>, Task> applyDelta)
        {
            var cursor = since;
            for (var page = 0; page < 40; page++)
            {
                var p = new JsonObject();
                p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
                p.SetNamedValue("p_since_event_id", JsonHelpers.CreateNumber(cursor));
                p.SetNamedValue("p_limit", JsonHelpers.CreateNumber(PageSize));
                var rows = ToObjectList(await RpcAsync(deltaRpc, p).ConfigureAwait(false));
                if (rows.Count == 0) break;
                var upserts = new List<JsonObject>();
                var deletes = new List<JsonObject>();
                foreach (var row in rows)
                {
                    var op = (JsonHelpers.GetString(row, "operation") ?? string.Empty).ToLowerInvariant();
                    if (op == "delete") deletes.Add(row);
                    else upserts.Add(row);
                    var eventId = JsonHelpers.GetLong(row, "event_id") ?? 0;
                    if (eventId > cursor) cursor = eventId;
                }
                await applyDelta(upserts, deletes).ConfigureAwait(false);
                if (rows.Count < PageSize) break;
            }
            return cursor;
        }

        private async Task<List<JsonObject>> PullLibrarySnapshotAsync(int profile)
        {
            var all = new List<JsonObject>();
            for (var offset = 0; offset < 20000; offset += PageSize)
            {
                var p = new JsonObject();
                p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
                p.SetNamedValue("p_limit", JsonHelpers.CreateNumber(PageSize));
                p.SetNamedValue("p_offset", JsonHelpers.CreateNumber(offset));
                var page = ToObjectList(await RpcAsync("sync_pull_library", p).ConfigureAwait(false));
                all.AddRange(page);
                if (page.Count < PageSize) break;
            }
            return all;
        }

        private async Task<List<JsonObject>> PullProgressSnapshotAsync(int profile)
        {
            var p = new JsonObject();
            p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
            return ToObjectList(await RpcAsync("sync_pull_watch_progress", p).ConfigureAwait(false));
        }

        private async Task<List<JsonObject>> PullWatchedSnapshotAsync(int profile)
        {
            var all = new List<JsonObject>();
            for (var offset = 0; offset < 20000; offset += PageSize)
            {
                var p = new JsonObject();
                p.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
                p.SetNamedValue("p_page", JsonHelpers.CreateNumber(offset / PageSize + 1));
                p.SetNamedValue("p_page_size", JsonHelpers.CreateNumber(PageSize));
                var page = ToObjectList(await RpcAsync("sync_pull_watched_items", p).ConfigureAwait(false));
                all.AddRange(page);
                if (page.Count < PageSize) break;
            }
            return all;
        }

        private Task ApplyLibrarySnapshot(List<JsonObject> rows)
        {
            var list = new List<LibraryItem>();
            foreach (var row in rows)
            {
                var item = LibraryFromRow(row);
                if (item != null) list.Add(item);
            }
            return RunOnUiAsync(() => _library.ReplaceLibrary(list));
        }

        private Task ApplyLibraryDelta(List<JsonObject> upserts, List<JsonObject> deletes)
        {
            return RunOnUiAsync(() =>
            {
                var map = _library.LibraryItems().ToDictionary(i => i.Id);
                foreach (var row in upserts)
                {
                    var item = LibraryFromRow(row);
                    if (item != null) map[item.Id] = item;
                }
                foreach (var row in deletes)
                {
                    var id = JsonHelpers.GetString(row, "content_id");
                    if (!string.IsNullOrEmpty(id)) map.Remove(id);
                }
                _library.ReplaceLibrary(map.Values);
            });
        }

        private Task ApplyProgressSnapshot(List<JsonObject> rows)
        {
            return RunOnUiAsync(() => MergeProgress(rows, null));
        }

        private Task ApplyProgressDelta(List<JsonObject> upserts, List<JsonObject> deletes)
        {
            var deletedKeys = new List<string>();
            foreach (var row in deletes)
            {
                var key = JsonHelpers.GetString(row, "progress_key");
                if (!string.IsNullOrEmpty(key)) deletedKeys.Add(key);
            }
            return RunOnUiAsync(() => MergeProgress(upserts, deletedKeys));
        }

        private void MergeProgress(List<JsonObject> rows, List<string> deletedKeys)
        {
            var local = _progress.AllProgress().ToDictionary(e => e.Key);
            if (deletedKeys != null)
            {
                foreach (var key in deletedKeys) local.Remove(key);
            }
            foreach (var row in rows)
            {
                var contentId = JsonHelpers.GetString(row, "content_id");
                if (string.IsNullOrEmpty(contentId)) continue;
                var season = JsonHelpers.GetInt(row, "season");
                var episode = JsonHelpers.GetInt(row, "episode");
                var key = JsonHelpers.GetString(row, "progress_key") ?? ProgressService.ProgressKey(contentId, season, episode);
                var remoteWatched = EpochMs(JsonHelpers.GetLong(row, "last_watched"));
                ProgressEntry mine;
                if (local.TryGetValue(key, out mine) && mine.LastWatched >= remoteWatched) continue;

                var merged = mine ?? new ProgressEntry();
                merged.Key = key;
                merged.ContentId = contentId;
                merged.ContentType = JsonHelpers.GetString(row, "content_type") ?? merged.ContentType;
                merged.VideoId = JsonHelpers.GetString(row, "video_id") ?? contentId;
                merged.Season = season;
                merged.Episode = episode;
                merged.Position = JsonHelpers.GetLong(row, "position") ?? 0;
                merged.Duration = JsonHelpers.GetLong(row, "duration") ?? 0;
                merged.LastWatched = remoteWatched;
                local[key] = merged;
            }
            _progress.ReplaceProgress(local.Values);
        }

        private Task ApplyWatchedSnapshot(List<JsonObject> rows)
        {
            return RunOnUiAsync(() => MergeWatched(rows, null));
        }

        private Task ApplyWatchedDelta(List<JsonObject> upserts, List<JsonObject> deletes)
        {
            return RunOnUiAsync(() => MergeWatched(upserts, deletes));
        }

        private async Task RunOnUiAsync(Action action)
        {
            if (_dispatcher == null || _dispatcher.HasThreadAccess)
            {
                action();
                return;
            }
            var tcs = new TaskCompletionSource<bool>();
            await _dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }).AsTask().ConfigureAwait(false);
            await tcs.Task.ConfigureAwait(false);
        }

        private static bool AddonsMatch(IReadOnlyList<Addon> current, List<KeyValuePair<string, bool>> incoming)
        {
            if (current == null || current.Count != incoming.Count) return false;
            for (var i = 0; i < incoming.Count; i++)
            {
                string normalized;
                try { normalized = StremioService.NormalizeAddonUrl(incoming[i].Key); }
                catch { normalized = incoming[i].Key; }
                if (!string.Equals(current[i].TransportUrl, normalized, StringComparison.OrdinalIgnoreCase)) return false;
                if ((current[i].Enabled != false) != incoming[i].Value) return false;
            }
            return true;
        }

        private void MergeWatched(List<JsonObject> rows, List<JsonObject> deletes)
        {
            var local = new Dictionary<string, WatchedMark>();
            foreach (var w in _progress.AllWatched())
            {
                local[ProgressService.WatchedKey(w.ContentId, w.Season, w.Episode)] = w;
            }
            if (deletes != null)
            {
                foreach (var row in deletes)
                {
                    var cid = JsonHelpers.GetString(row, "content_id");
                    if (string.IsNullOrEmpty(cid)) continue;
                    local.Remove(ProgressService.WatchedKey(cid, JsonHelpers.GetInt(row, "season"), JsonHelpers.GetInt(row, "episode")));
                }
            }
            foreach (var row in rows)
            {
                var cid = JsonHelpers.GetString(row, "content_id");
                if (string.IsNullOrEmpty(cid)) continue;
                var season = JsonHelpers.GetInt(row, "season");
                var episode = JsonHelpers.GetInt(row, "episode");
                var key = ProgressService.WatchedKey(cid, season, episode);
                local[key] = new WatchedMark
                {
                    ContentId = cid,
                    Type = JsonHelpers.GetString(row, "content_type"),
                    Season = season,
                    Episode = episode,
                    WatchedAt = EpochMs(JsonHelpers.GetLong(row, "watched_at")),
                    Title = JsonHelpers.GetString(row, "title") ?? string.Empty,
                };
            }
            _progress.ReplaceWatched(local.Values);
        }

        // ---------- Sync (Push) ----------

        private void SubscribeLocalChanges()
        {
            _stremio.AddonsChanged += (s, e) =>
            {
                if (_applyingRemote || !IsSignedIn) return;
                lock (_syncLock) { _pendingAddons = true; }
                SchedulePush(PushDebounceMs);
            };
            _library.LibraryChanged += (s, e) =>
            {
                if (_applyingRemote || !IsSignedIn || e == null || e.Replaced) return;
                lock (_syncLock)
                {
                    if (e.Added != null)
                    {
                        _pendingLibraryDeletes.Remove(e.Added.Id);
                        _pendingLibrary[e.Added.Id] = e.Added;
                    }
                    if (e.Removed != null)
                    {
                        _pendingLibrary.Remove(e.Removed.Id);
                        _pendingLibraryDeletes[e.Removed.Id] = new KeyValuePair<string, string>(e.Removed.Id, e.Removed.Type);
                    }
                }
                SchedulePush(PushDebounceMs);
            };
            _progress.ProgressChanged += (s, e) =>
            {
                if (_applyingRemote || !IsSignedIn || e == null || e.Replaced) return;
                var onlyEntry = e.Entry != null && (e.Removed == null || e.Removed.Count == 0);
                lock (_syncLock)
                {
                    if (e.Entry != null) _pendingProgress[e.Entry.Key] = e.Entry;
                    if (e.Removed != null)
                    {
                        foreach (var removed in e.Removed)
                        {
                            _pendingProgress.Remove(removed.Key);
                            _pendingProgressDeletes.Add(removed.Key);
                        }
                    }
                }
                if (onlyEntry) ScheduleProgressPush(e.Important);
                else SchedulePush(PushDebounceMs);
            };
            _progress.WatchedChanged += (s, e) =>
            {
                if (_applyingRemote || !IsSignedIn || e == null || e.Replaced || e.Imported || string.IsNullOrEmpty(e.ContentId)) return;
                var key = ProgressService.WatchedKey(e.ContentId, e.Season, e.Episode);
                lock (_syncLock)
                {
                    if (e.Value)
                    {
                        _pendingWatchedDeletes.Remove(key);
                        var obj = new JsonObject();
                        obj.SetNamedValue("content_id", JsonHelpers.CreateString(e.ContentId));
                        obj.SetNamedValue("content_type", JsonHelpers.CreateString(e.Type ?? (e.Season.HasValue ? "series" : "movie")));
                        obj.SetNamedValue("title", JsonHelpers.CreateString(e.Title ?? string.Empty));
                        obj.SetNamedValue("season", CreateNullableNumber(e.Season));
                        obj.SetNamedValue("episode", CreateNullableNumber(e.Episode));
                        obj.SetNamedValue("watched_at", JsonHelpers.CreateNumber(NowMs()));
                        _pendingWatched[key] = obj;
                    }
                    else
                    {
                        _pendingWatched.Remove(key);
                        var obj = new JsonObject();
                        obj.SetNamedValue("content_id", JsonHelpers.CreateString(e.ContentId));
                        obj.SetNamedValue("season", CreateNullableNumber(e.Season));
                        obj.SetNamedValue("episode", CreateNullableNumber(e.Episode));
                        _pendingWatchedDeletes[key] = obj;
                    }
                }
                SchedulePush(PushDebounceMs);
            };
        }

        private void SchedulePush(int delayMs)
        {
            lock (_syncLock)
            {
                if (_pushTimer != null) _pushTimer.Dispose();
                _pushTimer = new Timer(_ => { var ignored = PushAsync(); }, null, Math.Max(0, delayMs), Timeout.Infinite);
            }
        }

        private void ScheduleProgressPush(bool important)
        {
            var due = _lastProgressPushMs + ProgressPushIntervalMs - NowMs();
            if (important || due <= PushDebounceMs)
            {
                lock (_syncLock)
                {
                    if (_progressTimer != null) { _progressTimer.Dispose(); _progressTimer = null; }
                }
                SchedulePush(PushDebounceMs);
            }
            else
            {
                lock (_syncLock)
                {
                    if (_progressTimer == null)
                    {
                        _progressTimer = new Timer(_ =>
                        {
                            lock (_syncLock)
                            {
                                if (_progressTimer != null) { _progressTimer.Dispose(); _progressTimer = null; }
                            }
                            SchedulePush(0);
                        }, null, (int)Math.Min(due, int.MaxValue), Timeout.Infinite);
                    }
                }
            }
        }

        private async Task PushAsync()
        {
            if (!IsSignedIn) return;
            bool pushAddons;
            List<KeyValuePair<string, LibraryItem>> libUpserts;
            List<KeyValuePair<string, KeyValuePair<string, string>>> libDeletes;
            List<KeyValuePair<string, ProgressEntry>> progUpserts;
            List<string> progDeletes;
            List<KeyValuePair<string, JsonObject>> watchUpserts;
            List<KeyValuePair<string, JsonObject>> watchDeletes;

            lock (_syncLock)
            {
                pushAddons = _pendingAddons;
                _pendingAddons = false;
                libUpserts = _pendingLibrary.ToList();
                _pendingLibrary.Clear();
                libDeletes = _pendingLibraryDeletes.ToList();
                _pendingLibraryDeletes.Clear();
                progUpserts = _pendingProgress.ToList();
                _pendingProgress.Clear();
                progDeletes = _pendingProgressDeletes.ToList();
                _pendingProgressDeletes.Clear();
                watchUpserts = _pendingWatched.ToList();
                _pendingWatched.Clear();
                watchDeletes = _pendingWatchedDeletes.ToList();
                _pendingWatchedDeletes.Clear();
            }

            var profile = ActiveProfileIndex;
            var clientId = _store.SyncClientId();
            var anyFailed = false;

            if (pushAddons && AddonsProfileIndex() == profile)
            {
                var addons = _stremio.ListAddons();
                var arr = new JsonArray();
                for (var i = 0; i < addons.Count; i++)
                {
                    var obj = new JsonObject();
                    obj.SetNamedValue("url", JsonHelpers.CreateString(addons[i].TransportUrl));
                    obj.SetNamedValue("name", JsonHelpers.CreateString(StremioService.AddonName(addons[i])));
                    obj.SetNamedValue("enabled", JsonHelpers.CreateBool(addons[i].Enabled != false));
                    obj.SetNamedValue("sort_order", JsonHelpers.CreateNumber(i));
                    arr.Add(obj);
                }
                if (!await TryPushRpcAsync("sync_push_addons", profile, clientId, "p_addons", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { _pendingAddons = true; }
                    anyFailed = true;
                }
            }

            if (libUpserts.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var pair in libUpserts) arr.Add(LibraryToRow(pair.Value));
                if (!await TryPushRpcAsync("sync_push_library_items", profile, clientId, "p_items", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var p in libUpserts) if (!_pendingLibrary.ContainsKey(p.Key)) _pendingLibrary[p.Key] = p.Value; }
                    anyFailed = true;
                }
            }

            if (libDeletes.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var pair in libDeletes)
                {
                    var obj = new JsonObject();
                    obj.SetNamedValue("content_id", JsonHelpers.CreateString(pair.Value.Key));
                    obj.SetNamedValue("content_type", JsonHelpers.CreateString(pair.Value.Value));
                    arr.Add(obj);
                }
                if (!await TryPushRpcAsync("sync_delete_library_items", profile, clientId, "p_keys", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var p in libDeletes) if (!_pendingLibraryDeletes.ContainsKey(p.Key)) _pendingLibraryDeletes[p.Key] = p.Value; }
                    anyFailed = true;
                }
            }

            if (progUpserts.Count > 0)
            {
                _lastProgressPushMs = NowMs();
                var arr = new JsonArray();
                foreach (var pair in progUpserts)
                {
                    var e = pair.Value;
                    var obj = new JsonObject();
                    obj.SetNamedValue("content_id", JsonHelpers.CreateString(e.ContentId));
                    obj.SetNamedValue("content_type", JsonHelpers.CreateString(e.ContentType));
                    obj.SetNamedValue("video_id", JsonHelpers.CreateString(e.VideoId ?? e.ContentId));
                    obj.SetNamedValue("season", CreateNullableNumber(e.Season));
                    obj.SetNamedValue("episode", CreateNullableNumber(e.Episode));
                    obj.SetNamedValue("position", JsonHelpers.CreateNumber(e.Position));
                    obj.SetNamedValue("duration", JsonHelpers.CreateNumber(e.Duration));
                    obj.SetNamedValue("last_watched", JsonHelpers.CreateNumber(e.LastWatched > 0 ? e.LastWatched : NowMs()));
                    obj.SetNamedValue("progress_key", JsonHelpers.CreateString(e.Key));
                    arr.Add(obj);
                }
                if (!await TryPushRpcAsync("sync_push_watch_progress", profile, clientId, "p_entries", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var p in progUpserts) if (!_pendingProgress.ContainsKey(p.Key)) _pendingProgress[p.Key] = p.Value; }
                    anyFailed = true;
                }
            }

            if (progDeletes.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var key in progDeletes) arr.Add(JsonHelpers.CreateString(key));
                if (!await TryPushRpcAsync("sync_delete_watch_progress", profile, clientId, "p_keys", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var key in progDeletes) _pendingProgressDeletes.Add(key); }
                    anyFailed = true;
                }
            }

            if (watchUpserts.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var pair in watchUpserts) arr.Add(pair.Value);
                if (!await TryPushRpcAsync("sync_push_watched_items", profile, clientId, "p_items", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var p in watchUpserts) if (!_pendingWatched.ContainsKey(p.Key)) _pendingWatched[p.Key] = p.Value; }
                    anyFailed = true;
                }
            }

            if (watchDeletes.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var pair in watchDeletes) arr.Add(pair.Value);
                if (!await TryPushRpcAsync("sync_delete_watched_items", profile, clientId, "p_keys", arr).ConfigureAwait(false))
                {
                    lock (_syncLock) { foreach (var p in watchDeletes) if (!_pendingWatchedDeletes.ContainsKey(p.Key)) _pendingWatchedDeletes[p.Key] = p.Value; }
                    anyFailed = true;
                }
            }

            if (anyFailed)
            {
                var retryDelay = (int)Math.Max(60000, _cooldownUntilMs - NowMs());
                lock (_syncLock)
                {
                    if (_retryTimer != null) _retryTimer.Dispose();
                    _retryTimer = new Timer(_ => SchedulePush(0), null, retryDelay, Timeout.Infinite);
                }
            }
        }

        private async Task<bool> TryPushRpcAsync(string rpcName, int profile, string clientId, string paramName, IJsonValue paramValue)
        {
            try
            {
                var body = new JsonObject();
                body.SetNamedValue("p_profile_id", JsonHelpers.CreateNumber(profile));
                body.SetNamedValue("p_origin_client_id", JsonHelpers.CreateString(clientId));
                body.SetNamedValue(paramName, paramValue);
                await RpcAsync(rpcName, body).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Sync push " + rpcName + " failed", ex);
                return false;
            }
        }

        private void StartBackgroundSync()
        {
            StopBackgroundSync();
            _pullTimer = new Timer(_ =>
            {
                if (IsSignedIn)
                {
                    var ignored = PullAllAsync(false);
                }
            }, null, PullIntervalMs, PullIntervalMs);
        }

        private void StopBackgroundSync()
        {
            if (_pullTimer != null)
            {
                _pullTimer.Dispose();
                _pullTimer = null;
            }
        }

        // ---------- Stremio Import ----------

        public async Task<StremioImportSummary> ImportFromStremioAsync(string email, string password, Action<string> onStep = null)
        {
            const string api = "https://api.strem.io/api/";
            if (onStep != null) onStep("Signing in to Stremio…");

            var loginBody = new JsonObject();
            loginBody.SetNamedValue("type", JsonHelpers.CreateString("Login"));
            loginBody.SetNamedValue("email", JsonHelpers.CreateString((email ?? string.Empty).Trim()));
            loginBody.SetNamedValue("password", JsonHelpers.CreateString(password ?? string.Empty));
            loginBody.SetNamedValue("facebook", JsonHelpers.CreateBool(false));

            var loginResult = JsonHelpers.GetObject(await CallStremioAsync(api + "login", loginBody).ConfigureAwait(false));
            var authKey = JsonHelpers.GetString(loginResult, "authKey");
            if (string.IsNullOrEmpty(authKey)) throw new InvalidOperationException("Stremio didn't accept that email and password.");

            try
            {
                if (onStep != null) onStep("Copying addons…");
                var colBody = new JsonObject();
                colBody.SetNamedValue("type", JsonHelpers.CreateString("AddonCollectionGet"));
                colBody.SetNamedValue("authKey", JsonHelpers.CreateString(authKey));
                colBody.SetNamedValue("update", JsonHelpers.CreateBool(true));

                var colResult = JsonHelpers.GetObject(await CallStremioAsync(api + "addonCollectionGet", colBody).ConfigureAwait(false));
                var beforeCount = _stremio.ListAddons().Count;
                var toMerge = new List<Addon>();
                var addonsArray = JsonHelpers.GetArray(colResult, "addons");
                if (addonsArray != null)
                {
                    foreach (var entryVal in addonsArray)
                    {
                        var entry = JsonHelpers.GetObject(entryVal);
                        var transportUrl = JsonHelpers.GetString(entry, "transportUrl");
                        var manifestObj = JsonHelpers.GetObject(entry, "manifest");
                        if (string.IsNullOrEmpty(transportUrl) || manifestObj == null) continue;
                        if (Regex.IsMatch(transportUrl, @"^https?://(127\.0\.0\.1|localhost)", RegexOptions.IgnoreCase)) continue;
                        var manifest = AddonManifest.FromJson(JsonHelpers.Parse(manifestObj.Stringify()));
                        if (manifest != null) toMerge.Add(new Addon { TransportUrl = transportUrl, Manifest = manifest });
                    }
                }
                _stremio.MergeAddons(toMerge);
                var addedAddons = Math.Max(0, _stremio.ListAddons().Count - beforeCount);

                if (onStep != null) onStep("Copying library…");
                var dsBody = new JsonObject();
                dsBody.SetNamedValue("authKey", JsonHelpers.CreateString(authKey));
                dsBody.SetNamedValue("collection", JsonHelpers.CreateString("libraryItem"));
                dsBody.SetNamedValue("ids", new JsonArray());
                dsBody.SetNamedValue("all", JsonHelpers.CreateBool(true));

                var items = ToObjectList(await CallStremioAsync(api + "datastoreGet", dsBody).ConfigureAwait(false));
                var importedLibrary = new List<LibraryItem>();
                var importedProgress = 0;

                foreach (var item in items)
                {
                    var id = JsonHelpers.GetString(item, "_id");
                    var type = JsonHelpers.GetString(item, "type");
                    var removed = JsonHelpers.GetBool(item, "removed") ?? false;
                    var temp = JsonHelpers.GetBool(item, "temp") ?? false;
                    var state = JsonHelpers.GetObject(item, "state");
                    var timeOffset = JsonHelpers.GetLong(state, "timeOffset") ?? 0;
                    var duration = JsonHelpers.GetLong(state, "duration") ?? 0;
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(type) || (removed && timeOffset <= 0)) continue;

                    var addedAt = ParseIsoMs(JsonHelpers.GetString(item, "_ctime") ?? JsonHelpers.GetString(item, "_mtime"));
                    var name = JsonHelpers.GetString(item, "name") ?? string.Empty;
                    var poster = JsonHelpers.GetString(item, "poster");
                    if (!removed && !temp && !_library.InLibrary(id))
                    {
                        importedLibrary.Add(new LibraryItem
                        {
                            Id = id,
                            Type = type,
                            Name = name,
                            Poster = poster,
                            PosterShape = (JsonHelpers.GetString(item, "posterShape") ?? "POSTER").ToUpperInvariant(),
                            Background = JsonHelpers.GetString(item, "background"),
                            ReleaseInfo = JsonHelpers.GetString(item, "year"),
                            Genres = new List<string>(),
                            AddedAt = addedAt,
                        });
                    }

                    if (timeOffset > 0 && duration > 0)
                    {
                        var videoId = JsonHelpers.GetString(state, "video_id") ?? id;
                        var parsed = ProgressService.ParseVideoId(videoId, type);
                        var lastWatched = ParseIsoMs(JsonHelpers.GetString(state, "lastWatched"), addedAt);
                        _progress.SaveProgress(new ProgressEntry
                        {
                            ContentId = id,
                            ContentType = type,
                            VideoId = videoId,
                            Season = parsed.Season,
                            Episode = parsed.Episode,
                            Position = timeOffset,
                            Duration = duration,
                            Title = name,
                            Poster = poster,
                            LastWatched = lastWatched,
                        }, false, true);
                        importedProgress++;
                    }
                    else if (type == "movie" && ((JsonHelpers.GetInt(state, "timesWatched") ?? 0) > 0 || (JsonHelpers.GetBool(state, "flaggedWatched") ?? false)) && !_progress.IsWatched(id, null, null))
                    {
                        _progress.MarkWatched(id, null, null, true, name, "movie");
                    }
                }

                if (importedLibrary.Count > 0) _library.AddImportedLibraryItems(importedLibrary);
                return new StremioImportSummary { Addons = addedAddons, Library = importedLibrary.Count, Progress = importedProgress };
            }
            finally
            {
                try
                {
                    var logoutBody = new JsonObject();
                    logoutBody.SetNamedValue("type", JsonHelpers.CreateString("Logout"));
                    logoutBody.SetNamedValue("authKey", JsonHelpers.CreateString(authKey));
                    await CallStremioAsync(api + "logout", logoutBody).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort Stremio logout.
                }
            }
        }

        private static async Task<IJsonValue> CallStremioAsync(string url, JsonObject body)
        {
            var val = await HttpService.RequestJsonAsync(url, "POST", body.Stringify(), 30000).ConfigureAwait(false);
            var obj = JsonHelpers.GetObject(val);
            if (obj != null && obj.ContainsKey("error"))
            {
                var errVal = obj.GetNamedValue("error");
                if (errVal != null && errVal.ValueType != JsonValueType.Null)
                {
                    var errObj = JsonHelpers.GetObject(errVal);
                    var msg = errObj != null ? JsonHelpers.GetString(errObj, "message") : JsonHelpers.GetString(errVal);
                    throw new InvalidOperationException(string.IsNullOrEmpty(msg) ? "Stremio refused the request." : msg);
                }
            }
            return obj != null && obj.ContainsKey("result") ? obj.GetNamedValue("result") : null;
        }

        // ---------- Helpers ----------

        private async Task<Dictionary<string, long>> ReadCursorsAsync()
        {
            var result = new Dictionary<string, long>();
            var obj = JsonHelpers.GetObject(await _store.ReadProfileJsonAsync(CursorsProfileName).ConfigureAwait(false));
            if (obj == null) return result;
            foreach (var pair in obj)
            {
                var v = JsonHelpers.GetLong(pair.Value);
                if (v.HasValue) result[pair.Key] = v.Value;
            }
            return result;
        }

        private Task WriteCursorsAsync(Dictionary<string, long> cursors)
        {
            var obj = new JsonObject();
            foreach (var pair in cursors) obj.SetNamedValue(pair.Key, JsonHelpers.CreateNumber(pair.Value));
            return _store.WriteProfileJsonAsync(CursorsProfileName, obj);
        }

        private static LibraryItem LibraryFromRow(JsonObject row)
        {
            var id = JsonHelpers.GetString(row, "content_id");
            if (string.IsNullOrEmpty(id)) return null;
            return new LibraryItem
            {
                Id = id,
                Type = JsonHelpers.GetString(row, "content_type") ?? "movie",
                Name = JsonHelpers.GetString(row, "name") ?? string.Empty,
                Poster = JsonHelpers.GetString(row, "poster"),
                PosterShape = (JsonHelpers.GetString(row, "poster_shape") ?? "POSTER").ToUpperInvariant(),
                Background = JsonHelpers.GetString(row, "background"),
                Logo = JsonHelpers.GetString(row, "logo"),
                Description = JsonHelpers.GetString(row, "description"),
                ReleaseInfo = JsonHelpers.GetString(row, "release_info"),
                ImdbRating = JsonHelpers.GetString(row, "imdb_rating"),
                Genres = JsonHelpers.GetStringList(row, "genres") ?? new List<string>(),
                AddedAt = EpochMs(JsonHelpers.GetLong(row, "added_at")),
            };
        }

        private static JsonObject LibraryToRow(LibraryItem item)
        {
            var obj = new JsonObject();
            obj.SetNamedValue("content_id", JsonHelpers.CreateString(item.Id));
            obj.SetNamedValue("content_type", JsonHelpers.CreateString(item.Type));
            obj.SetNamedValue("name", JsonHelpers.CreateString(item.Name ?? string.Empty));
            obj.SetNamedValue("poster", JsonHelpers.CreateString(item.Poster));
            obj.SetNamedValue("poster_shape", JsonHelpers.CreateString((item.PosterShape ?? "POSTER").ToUpperInvariant()));
            obj.SetNamedValue("background", JsonHelpers.CreateString(item.Background));
            obj.SetNamedValue("logo", JsonHelpers.CreateString(item.Logo));
            obj.SetNamedValue("description", JsonHelpers.CreateString(item.Description));
            obj.SetNamedValue("release_info", JsonHelpers.CreateString(item.ReleaseInfo));
            double rating;
            obj.SetNamedValue("imdb_rating", !string.IsNullOrEmpty(item.ImdbRating) && double.TryParse(item.ImdbRating, NumberStyles.Float, CultureInfo.InvariantCulture, out rating)
                ? (IJsonValue)JsonHelpers.CreateNumber(rating)
                : JsonValue.CreateNullValue());
            var genres = new JsonArray();
            if (item.Genres != null)
            {
                foreach (var g in item.Genres) genres.Add(JsonHelpers.CreateString(g));
            }
            obj.SetNamedValue("genres", genres);
            obj.SetNamedValue("addon_base_url", JsonValue.CreateNullValue());
            obj.SetNamedValue("added_at", JsonHelpers.CreateNumber(item.AddedAt > 0 ? item.AddedAt : NowMs()));
            return obj;
        }

        private static JsonObject FirstArrayObject(IJsonValue value)
        {
            if (value == null || value.ValueType != JsonValueType.Array) return null;
            var array = value.GetArray();
            return array.Count > 0 ? JsonHelpers.GetObject(array[0]) : null;
        }

        private static List<JsonObject> ToObjectList(IJsonValue value)
        {
            var list = new List<JsonObject>();
            if (value == null || value.ValueType != JsonValueType.Array) return list;
            foreach (var item in value.GetArray())
            {
                var obj = JsonHelpers.GetObject(item);
                if (obj != null) list.Add(obj);
            }
            return list;
        }

        private static IJsonValue CreateNullableNumber(int? value)
        {
            return value.HasValue ? (IJsonValue)JsonHelpers.CreateNumber(value.Value) : JsonValue.CreateNullValue();
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static long EpochMs(long? value)
        {
            if (!value.HasValue || value.Value <= 0) return NowMs();
            return value.Value < 1000000000000L ? value.Value * 1000L : value.Value;
        }

        private static long ParseIsoMs(string iso, long? fallback = null)
        {
            DateTimeOffset dto;
            if (!string.IsNullOrEmpty(iso) && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
            {
                return dto.ToUnixTimeMilliseconds();
            }
            return fallback ?? NowMs();
        }

        private void RaiseAccountChanged()
        {
            var handler = AccountChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }
    }
}
