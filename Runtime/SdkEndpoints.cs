using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PlaySuperUnity
{
    /// <summary>
    /// The PlaySuper region a game's API key belongs to. India and US are separate
    /// deployments with separate databases: a key issued in one is unknown to the
    /// other, so every request has to reach the region that issued it.
    /// </summary>
    public enum PlaySuperRegion
    {
        /// <summary>Find the region from the API key on first launch, then remember it.</summary>
        Auto = 0,
        India = 1,
        US = 2,
    }

    /// <summary>
    /// Resolves the PlaySuper API and store base URLs at runtime.
    ///
    /// Two inputs pick the endpoints: the environment (UAT when the game initialises
    /// with isDev, production otherwise) and the region of the game's API key. Each
    /// pair has its own baked API and store URL, all on hosts pinned to one region.
    /// The shared hosts (api.playsuper.club, store.playsuper.club) route by where the
    /// player is, not by the game's region, so a US game played from India would
    /// reach the India API and be rejected; the SDK never uses them.
    ///
    /// Region: the explicit value passed to Initialize, or, for Auto, the value
    /// remembered for this key, or, on the first launch with a key, the region whose
    /// API accepts it (both are probed in parallel). Every request awaits
    /// <see cref="WhenReady"/>, so nothing is sent before the region is known.
    ///
    /// Endpoints within a region: the remote config file (Constants.SDK_CONFIG_URL) →
    /// the last remote value that passed a health probe (persisted in PlayerPrefs) →
    /// the baked URL. The config is a static JSON file on Google Cloud Storage,
    /// deliberately outside playsuper.club so it still answers when that zone or our
    /// load balancer does not. It is fetched once per launch and again on resume after
    /// an hour, with If-None-Match so an unchanged file costs a 304. One probe runs
    /// only when the resolved URL changes, and a URL that fails it is never adopted —
    /// so a bad config cannot move devices off a working host.
    ///
    /// File format (v1):
    /// {
    ///   "schemaVersion": 1,
    ///   "prod": {
    ///     "apiUrl": "...", "storeUrl": "...",
    ///     "regions": { "india": { "apiUrl": "...", "storeUrl": "..." }, "us": { ... } },
    ///     "apps": { "&lt;bundle id&gt;": { "apiUrl": "...", "storeUrl": "..." } }
    ///   },
    ///   "uat": { ... }
    /// }
    /// Precedence: apps[bundle id] → regions[region] → the environment's own fields,
    /// which predate regions and so apply to India only. A field left out means the
    /// baked URL. "dev" is still read when there is no "uat" block, for files written
    /// before the rename.
    /// </summary>
    internal static class SdkEndpoints
    {
        private const int ProbeTimeoutSeconds = 10;
        private const int ConfigTimeoutSeconds = 5;
        private static readonly TimeSpan ConfigRefreshInterval = TimeSpan.FromHours(1);

        // Remote overrides persisted by SDK 4.8.0 and earlier, before endpoints were
        // per region. Their values may be India hosts, so they are dropped rather than
        // carried into a region they were never meant for.
        private static readonly string[] LegacyPrefsKeys =
            { "ps_api_url", "ps_api_url_dev", "ps_store_url", "ps_store_url_dev" };

        // Store pages that may host the store but are not this build's baked hosts:
        // the shared geo-routed host and the pre-UAT sandbox host. Links to them
        // still come back from older server responses and must keep credentials.
        private static readonly string[] OtherStoreUrls =
            { "https://store.playsuper.club/", "https://dev-store.playsuper.club/" };

        private static bool isDev;
        private static bool applying;

        // Bumped on every Initialize so a probe still in flight from before a
        // Dispose/Initialize cycle cannot write into the new environment.
        private static int generation;

        // A candidate that failed its probe is not retried for the rest of the session,
        // so a bad config costs one request per session rather than one per refresh.
        private static string rejectedApiUrl;
        private static string rejectedStoreUrl;

        private static bool fetchingConfig;
        private static DateTime lastConfigFetchUtc;
        // Kept for the session only: the first fetch of each launch always reads the
        // whole file, so a value a previous session rejected gets another probe.
        private static string configEtag;

        private static string regionPrefsKey;
        private static Task regionReady = Task.CompletedTask;

        /// <summary>API base URL, no trailing slash (e.g. https://api-india.playsuper.club).</summary>
        internal static string ApiUrl { get; private set; } = Constants.prodApiUrlIndia;

        /// <summary>Store base URL, always with a trailing slash (e.g. https://store-gcp-india.playsuper.club/).</summary>
        internal static string StoreUrl { get; private set; } = Constants.prodStoreUrlIndia;

        /// <summary>The region requests go to. India until an Auto lookup finds otherwise.</summary>
        internal static PlaySuperRegion Region { get; private set; } = PlaySuperRegion.India;

        /// <summary>True once the region is settled for this session.</summary>
        internal static bool IsReady => regionReady.IsCompleted;

        internal static string DefaultApiUrl => BakedApiUrl(isDev, Region);
        internal static string DefaultStoreUrl => BakedStoreUrl(isDev, Region);

        internal static string BakedApiUrl(bool dev, PlaySuperRegion region)
        {
            if (region == PlaySuperRegion.US)
                return dev ? Constants.uatApiUrlUs : Constants.prodApiUrlUs;
            return dev ? Constants.uatApiUrlIndia : Constants.prodApiUrlIndia;
        }

        internal static string BakedStoreUrl(bool dev, PlaySuperRegion region)
        {
            if (region == PlaySuperRegion.US)
                return dev ? Constants.uatStoreUrlUs : Constants.prodStoreUrlUs;
            return dev ? Constants.uatStoreUrlIndia : Constants.prodStoreUrlIndia;
        }

        private static string EnvTag => isDev ? "uat" : "prod";

        internal static string RegionTag(PlaySuperRegion region) =>
            region == PlaySuperRegion.US ? "us" : "india";

        // Separate keys per environment and region so neither switch mixes hosts.
        private static string ApiPrefsKey => $"ps_api_url_{EnvTag}_{RegionTag(Region)}";
        private static string StorePrefsKey => $"ps_store_url_{EnvTag}_{RegionTag(Region)}";

        /// <summary>
        /// Every request awaits this before reading <see cref="ApiUrl"/>. Already
        /// complete unless this is the first launch with this key and region Auto, in
        /// which case it completes when the region lookup does (at most one probe
        /// timeout).
        /// </summary>
        internal static Task WhenReady() => regionReady;

        /// <summary>
        /// Settle the environment and region for this session. With an explicit or a
        /// remembered region the endpoints are known synchronously, so every request
        /// made during init already goes to the right host.
        /// </summary>
        internal static void Initialize(bool dev, string apiKey, PlaySuperRegion requested = PlaySuperRegion.Auto)
        {
            isDev = dev;
            generation++;
            applying = false;
            rejectedApiUrl = null;
            rejectedStoreUrl = null;
            fetchingConfig = false;
            lastConfigFetchUtc = DateTime.MinValue;
            configEtag = null;

            DropLegacyPrefs();

            regionPrefsKey = $"ps_region_{EnvTag}_{KeyFingerprint(apiKey)}";

            if (requested != PlaySuperRegion.Auto)
            {
                Region = requested;
                regionReady = Task.CompletedTask;
            }
            else
            {
                PlaySuperRegion remembered = ParseRegion(PlayerPrefs.GetString(regionPrefsKey, ""));
                if (remembered != PlaySuperRegion.Auto)
                {
                    Region = remembered;
                    regionReady = Task.CompletedTask;
                }
                else
                {
                    Region = PlaySuperRegion.India;
                    regionReady = DetectRegion(apiKey, generation);
                }
            }

            LoadPersistedEndpoints();
        }

        private static void LoadPersistedEndpoints()
        {
            ApiUrl = NormalizeApiUrl(PlayerPrefs.GetString(ApiPrefsKey, "")) ?? DefaultApiUrl;
            StoreUrl = NormalizeStoreUrl(PlayerPrefs.GetString(StorePrefsKey, "")) ?? DefaultStoreUrl;

            if (ApiUrl != DefaultApiUrl || StoreUrl != DefaultStoreUrl)
            {
                Debug.Log($"[PlaySuper][Endpoints] Using remote endpoints from last session: api={ApiUrl}, store={StoreUrl}");
            }
        }

        private enum KeyProbe { Accepted, Rejected, Unreachable }

        /// <summary>
        /// Ask both regions' APIs, in parallel, whether they know this key, and keep
        /// the region that does. Only a definite answer is remembered: when neither
        /// accepts it (offline, or a key that is wrong everywhere) the session stays on
        /// India, as SDKs before regions did, and the next launch asks again.
        /// </summary>
        private static async Task DetectRegion(string apiKey, int gen)
        {
            try
            {
                Task<KeyProbe> india = ProbeKey(BakedApiUrl(isDev, PlaySuperRegion.India), apiKey);
                Task<KeyProbe> us = ProbeKey(BakedApiUrl(isDev, PlaySuperRegion.US), apiKey);
                KeyProbe indiaResult = await india;
                KeyProbe usResult = await us;
                if (gen != generation) return;

                PlaySuperRegion found =
                    indiaResult == KeyProbe.Accepted ? PlaySuperRegion.India
                    : usResult == KeyProbe.Accepted ? PlaySuperRegion.US
                    : PlaySuperRegion.Auto;

                if (found == PlaySuperRegion.Auto)
                {
                    Debug.LogWarning($"[PlaySuper][Endpoints] Could not find the region for this API key (india: {indiaResult}, us: {usResult}) - using India for this session");
                    return;
                }

                PlayerPrefs.SetString(regionPrefsKey, RegionTag(found));
                PlayerPrefsSaveManager.ScheduleSave();

                if (found != Region)
                {
                    Region = found;
                    LoadPersistedEndpoints();
                }
                Debug.Log($"[PlaySuper][Endpoints] Region {RegionTag(found)}: api={ApiUrl}, store={StoreUrl}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PlaySuper][Endpoints] Region lookup failed: {ex.Message} - using India for this session");
            }
        }

        // The request GameManager.GetGameData makes. 2xx: this region issued the key.
        // 401/403: it did not. Anything else says nothing about the key.
        private static async Task<KeyProbe> ProbeKey(string apiUrl, string apiKey)
        {
            using (var request = UnityWebRequest.Get($"{apiUrl}/player/game"))
            {
                request.timeout = ProbeTimeoutSeconds;
                request.SetRequestHeader("x-api-key", apiKey ?? "");
                var operation = request.SendWebRequest();
                while (!operation.isDone)
                    await Task.Yield();

                if (request.result == UnityWebRequest.Result.Success)
                    return KeyProbe.Accepted;
                if (request.responseCode == 401 || request.responseCode == 403)
                    return KeyProbe.Rejected;
                return KeyProbe.Unreachable;
            }
        }

        private static PlaySuperRegion ParseRegion(string value)
        {
            switch ((value ?? "").Trim().ToLowerInvariant())
            {
                case "india": return PlaySuperRegion.India;
                case "us": return PlaySuperRegion.US;
                default: return PlaySuperRegion.Auto;
            }
        }

        // The remembered region is per key, so a game that ships a new key (or a
        // second game on the same device) looks its own region up. Hashed so the key
        // itself is not written to PlayerPrefs a second time.
        private static string KeyFingerprint(string apiKey)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(apiKey ?? ""));
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static void DropLegacyPrefs()
        {
            bool dropped = false;
            foreach (string key in LegacyPrefsKeys)
            {
                if (!PlayerPrefs.HasKey(key)) continue;
                PlayerPrefs.DeleteKey(key);
                dropped = true;
            }
            if (dropped) PlayerPrefsSaveManager.ScheduleSave();
        }

        /// <summary>
        /// Fetch the remote config and apply it. Fire-and-forget from the main thread.
        /// Unless forced, does nothing within an hour of the last successful fetch.
        /// Waits for the region first, so the config is read for the right one.
        ///
        /// A 404 is an answer — there is no config, so the baked URLs apply. Any other
        /// failure (offline, 5xx, a private bucket, a malformed file) is not, and the
        /// current endpoints stay as they are.
        /// </summary>
        internal static async Task RefreshFromConfig(bool force = false)
        {
            if (fetchingConfig) return;
            if (!force && DateTime.UtcNow - lastConfigFetchUtc < ConfigRefreshInterval) return;
            fetchingConfig = true;
            int gen = generation;

            try
            {
                await regionReady;
                if (gen != generation) return;

                string apiUrl = null;
                string storeUrl = null;

                using (var request = UnityWebRequest.Get(Constants.SDK_CONFIG_URL))
                {
                    request.timeout = ConfigTimeoutSeconds;
                    if (!string.IsNullOrEmpty(configEtag))
                        request.SetRequestHeader("If-None-Match", configEtag);

                    var operation = request.SendWebRequest();
                    while (!operation.isDone)
                        await Task.Yield();
                    if (gen != generation) return;

                    if (request.responseCode == 304)
                    {
                        lastConfigFetchUtc = DateTime.UtcNow;
                        return;
                    }

                    if (request.responseCode == 404)
                    {
                        lastConfigFetchUtc = DateTime.UtcNow;
                        // apiUrl / storeUrl stay null: the baked URLs.
                    }
                    else if (request.result != UnityWebRequest.Result.Success)
                    {
                        Debug.LogWarning($"[PlaySuper][Endpoints] Remote config unavailable ({request.responseCode} {request.error}) - keeping {ApiUrl}");
                        return;
                    }
                    else if (!TryResolveConfig(request.downloadHandler.text, isDev, Region, Application.identifier, out apiUrl, out storeUrl))
                    {
                        Debug.LogWarning("[PlaySuper][Endpoints] Ignoring remote config - not a valid v1 file");
                        return;
                    }
                    else
                    {
                        configEtag = request.GetResponseHeader("ETag");
                        lastConfigFetchUtc = DateTime.UtcNow;
                    }
                }

                await ApplyRemote(apiUrl, storeUrl);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PlaySuper][Endpoints] Failed to refresh remote config: {ex.Message}");
            }
            finally
            {
                if (gen == generation) fetchingConfig = false;
            }
        }

        /// <summary>
        /// Pick this app's URLs out of a v1 config file. Precedence: <c>apps[bundleId]</c>
        /// → <c>regions[region]</c> → the environment's own fields, for India only. A
        /// field left out resolves to null (the baked URL). Returns false only when the
        /// file itself is unusable.
        /// </summary>
        internal static bool TryResolveConfig(string json, bool dev, PlaySuperRegion region, string bundleId, out string apiUrl, out string storeUrl)
        {
            apiUrl = null;
            storeUrl = null;

            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception)
            {
                return false;
            }

            var version = root["schemaVersion"];
            if (version == null || version.Type != JTokenType.Integer || version.Value<int>() != 1)
                return false;

            var env = dev
                ? (root["uat"] as JObject ?? root["dev"] as JObject)
                : root["prod"] as JObject;
            if (env == null) return true;

            var app = string.IsNullOrEmpty(bundleId) ? null : (env["apps"] as JObject)?[bundleId] as JObject;
            var regional = (env["regions"] as JObject)?[RegionTag(region)] as JObject;
            // The environment-wide fields were written when every game was India; read
            // for a US game they would send it to India hosts.
            var envWide = region == PlaySuperRegion.US ? null : env;

            apiUrl = StringField(app, "apiUrl") ?? StringField(regional, "apiUrl") ?? StringField(envWide, "apiUrl");
            storeUrl = StringField(app, "storeUrl") ?? StringField(regional, "storeUrl") ?? StringField(envWide, "storeUrl");
            return true;
        }

        private static string StringField(JObject obj, string key)
        {
            var token = obj?[key];
            return token != null && token.Type == JTokenType.String ? token.Value<string>() : null;
        }

        /// <summary>
        /// Apply resolved URLs. Null means the baked default; a malformed, non-https or
        /// off-domain value is treated the same way.
        /// </summary>
        internal static async Task ApplyRemote(string remoteApiUrl, string remoteStoreUrl)
        {
            if (applying) return;
            applying = true;
            int gen = generation;

            try
            {
                string api = Resolve(remoteApiUrl, NormalizeApiUrl, DefaultApiUrl, "api");
                if (api != ApiUrl && api != rejectedApiUrl)
                {
                    bool healthy = await ProbeApi(api);
                    if (gen != generation) return;
                    if (healthy)
                    {
                        Debug.Log($"[PlaySuper][Endpoints] API endpoint switched: {ApiUrl} -> {api}");
                        ApiUrl = api;
                        Persist(ApiPrefsKey, api, DefaultApiUrl);
                    }
                    else
                    {
                        Debug.LogWarning($"[PlaySuper][Endpoints] API endpoint {api} failed health probe - staying on {ApiUrl}");
                        rejectedApiUrl = api;
                    }
                }

                string store = Resolve(remoteStoreUrl, NormalizeStoreUrl, DefaultStoreUrl, "store");
                if (store != StoreUrl && store != rejectedStoreUrl)
                {
                    bool healthy = await ProbeStore(store);
                    if (gen != generation) return;
                    if (healthy)
                    {
                        Debug.Log($"[PlaySuper][Endpoints] Store endpoint switched: {StoreUrl} -> {store}");
                        StoreUrl = store;
                        Persist(StorePrefsKey, store, DefaultStoreUrl);
                    }
                    else
                    {
                        Debug.LogWarning($"[PlaySuper][Endpoints] Store endpoint {store} failed health probe - staying on {StoreUrl}");
                        rejectedStoreUrl = store;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PlaySuper][Endpoints] Failed to apply remote endpoints: {ex.Message}");
            }
            finally
            {
                if (gen == generation) applying = false;
            }
        }

        /// <summary>
        /// True if the URL is on a PlaySuper store host: the current one, any baked one
        /// (either environment, either region) or the shared and pre-UAT hosts. Used
        /// to decide whether a WebView page should receive credentials.
        /// </summary>
        internal static bool IsStoreUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (ContainsHost(url, StoreUrl)) return true;
            foreach (bool dev in new[] { false, true })
            {
                if (ContainsHost(url, BakedStoreUrl(dev, PlaySuperRegion.India))) return true;
                if (ContainsHost(url, BakedStoreUrl(dev, PlaySuperRegion.US))) return true;
            }
            foreach (string other in OtherStoreUrls)
            {
                if (ContainsHost(url, other)) return true;
            }
            return false;
        }

        private static bool ContainsHost(string url, string baseUrl)
        {
            return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                && url.IndexOf(uri.Host, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Resolve(string remote, Func<string, string> normalize, string fallback, string label)
        {
            if (string.IsNullOrEmpty(remote)) return fallback;

            string normalized = normalize(remote);
            if (normalized == null)
            {
                Debug.LogWarning($"[PlaySuper][Endpoints] Ignoring remote {label} URL '{remote}' - must be an absolute https URL on playsuper.club or playsuper.ai");
                return fallback;
            }
            return normalized;
        }

        private static string NormalizeApiUrl(string url)
        {
            return IsAllowedUrl(url) ? url.Trim().TrimEnd('/') : null;
        }

        private static string NormalizeStoreUrl(string url)
        {
            return IsAllowedUrl(url) ? url.Trim().TrimEnd('/') + "/" : null;
        }

        // These hosts receive the game's API key, player tokens and store credentials,
        // so a remote value may only move traffic between PlaySuper's own domains —
        // whatever is written into the config file, or into a bucket squatting its name.
        private static bool IsAllowedUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && string.IsNullOrEmpty(uri.Query)
                && (IsHostUnder(uri.Host, "playsuper.club") || IsHostUnder(uri.Host, "playsuper.ai"));
        }

        private static bool IsHostUnder(string host, string domain)
        {
            return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        }

        // The default is never persisted: that way a later SDK build with a new baked
        // URL takes effect instead of being pinned to this build's value.
        private static void Persist(string key, string value, string defaultValue)
        {
            if (value == defaultValue)
                PlayerPrefs.DeleteKey(key);
            else
                PlayerPrefs.SetString(key, value);
            PlayerPrefsSaveManager.ScheduleSave();
        }

        // Same request GameManager.GetGameData makes, so passing it means the host is a
        // PlaySuper API that accepts this game's key.
        private static async Task<bool> ProbeApi(string apiUrl)
        {
            using (var request = UnityWebRequest.Get($"{apiUrl}/player/game"))
            {
                request.timeout = ProbeTimeoutSeconds;
                request.SetRequestHeader("x-api-key", PlaySuperUnitySDK.GetApiKey() ?? "");
                PlaySuperUnitySDK.ApplyGameUuidHeader(request);
                var operation = request.SendWebRequest();
                while (!operation.isDone)
                    await Task.Yield();
                return request.result == UnityWebRequest.Result.Success;
            }
        }

        private static async Task<bool> ProbeStore(string storeUrl)
        {
            using (var request = UnityWebRequest.Head(storeUrl))
            {
                request.timeout = ProbeTimeoutSeconds;
                var operation = request.SendWebRequest();
                while (!operation.isDone)
                    await Task.Yield();
                return request.result == UnityWebRequest.Result.Success;
            }
        }
    }
}
