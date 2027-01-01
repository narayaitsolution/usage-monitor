using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsageMonitor
{
    static partial class Fetcher
    {
        internal static void FetchGeminiQuota(ProviderStatus status, string accessToken,
            GeminiQuotaCache cache, string cloudCodeUrl, CancellationToken token)
        {
            if (cache.Project == null)
            {
                object lca = Json.Parse(GeminiOAuth.PostQuota(cloudCodeUrl + "loadCodeAssist", accessToken,
                    "{\"metadata\":{\"ideType\":\"ANTIGRAVITY\",\"platform\":\"PLATFORM_UNSPECIFIED\",\"pluginType\":\"GEMINI\"}}", token));
                cache.Project = Json.Str(lca, "cloudaicompanionProject");
                cache.Plan = ShortPlanName(Json.Str(Json.Obj(lca, "paidTier"), "name") ?? Json.Str(Json.Obj(lca, "currentTier"), "name"));
            }
            status.Plan = cache.Plan;

            object root = Json.Parse(GeminiOAuth.PostQuota(cloudCodeUrl + "retrieveUserQuotaSummary", accessToken,
                "{\"project\":" + JsonString(cache.Project ?? "") + "}", token));
            var groups = Json.Get(root, "groups") as object[] ?? new object[0];
            foreach (object gr in groups)
            {
                string group = ShortGroupName(Json.Str(gr, "displayName"));
                var buckets = Json.Get(gr, "buckets") as object[] ?? new object[0];
                foreach (object b in buckets)
                {
                    if (Json.Get(b, "disabled") is bool && (bool)Json.Get(b, "disabled")) continue;
                    string win = WindowLabel(Json.Str(b, "window"), Json.Str(b, "displayName"));
                    var w = new UsageWindow(group != null ? win + " \u00b7 " + group : win);
                    double? frac = Json.Num(b, "remainingFraction");
                    double? amount = Json.Num(b, "remainingAmount");
                    // a used-up bucket omits remainingFraction (proto default 0)
                    if (!frac.HasValue && !amount.HasValue) frac = 0;
                    if (frac.HasValue) w.Percent = Math.Max(0, Math.Min(100, (1 - frac.Value) * 100));
                    else w.Label += L.T(" (sisa ", " (") + amount.Value + L.T(")", " left)");
                    w.ResetAt = ParseIso(Json.Str(b, "resetTime"));
                    status.MoreRows.Add(w);
                }
            }

            // Gemini models are not in the quota summary: their shared limit comes per model from fetchAvailableModels
            if (!status.MoreRows.Exists(r => r.Label.Contains("Gemini")))
            {
                try
                {
                    object fam = Json.Parse(GeminiOAuth.PostQuota(cloudCodeUrl + "fetchAvailableModels", accessToken,
                        "{\"project\":" + JsonString(cache.Project ?? "") + "}", token));
                    var models = Json.Obj(fam, "models");
                    double? minFrac = null; DateTime? reset = null;
                    if (models != null)
                        foreach (var kv in models)
                        {
                            if (!kv.Key.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)) continue;
                            var qi = Json.Obj(kv.Value, "quotaInfo");
                            DateTime? r = ParseIso(Json.Str(qi, "resetTime"));
                            if (qi == null || !r.HasValue) continue;
                            double f = Json.Num(qi, "remainingFraction") ?? 0;
                            if (!minFrac.HasValue || f < minFrac.Value) minFrac = f;
                            if (!reset.HasValue || r.Value < reset.Value) reset = r;
                        }
                    if (minFrac.HasValue)
                    {
                        var w = new UsageWindow(WindowLabel("weekly", null) + " \u00b7 Gemini");
                        w.Percent = Math.Max(0, Math.Min(100, (1 - minFrac.Value) * 100));
                        w.ResetAt = reset;
                        status.MoreRows.Add(w);
                    }
                }
                catch (HttpException ex) { if (status.MoreRows.Count == 0) throw; status.Infos.Add("Gemini: HTTP " + ex.Code); }
            }
            if (status.MoreRows.Count == 0) status.Infos.Add(L.T("Tidak ada batas kuota untuk akun ini.", "No quota limits reported for this account."));
        }
    }

    sealed class UsageDispatch
    {
        const int BodyLimit = 1024 * 1024;
        const int GeminiFetchTimeoutMs = 30000, GeminiRevokeTimeoutMs = 5000;
        readonly Control dispatcher;
        readonly CancellationTokenSource stopping = new CancellationTokenSource();
        readonly Dictionary<WebAccount, Task<ProviderStatus>> running = new Dictionary<WebAccount, Task<ProviderStatus>>();
        readonly Dictionary<string, GeminiUsage> gemini = new Dictionary<string, GeminiUsage>();
        Task<List<string>> geminiCandidates;

        internal sealed class GeminiUsage
        {
            readonly GeminiOAuth oauth;
            readonly string cloudCodeUrl;
            readonly WebAccount account;
            readonly GeminiQuotaCache quota = new GeminiQuotaCache();
            GeminiTokenStore credentials;
            bool needsSave;
            ProviderStatus lastResult;
            DateTime lastFetchTime;
            DateTime? blockedUntil;

            public GeminiUsage(GeminiOAuth oauth, string cloudCodeUrl, WebAccount account)
            {
                this.oauth = oauth;
                this.cloudCodeUrl = cloudCodeUrl;
                this.account = account;
            }

            public string RefreshToken { get { return credentials == null ? null : credentials.RefreshToken; } }

            public ProviderStatus Fetch(string folder, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (credentials == null) credentials = GeminiTokenStore.Load(folder);
                if (credentials == null || string.IsNullOrEmpty(credentials.RefreshToken)
                    || string.IsNullOrEmpty(credentials.ClientSecret))
                    return ErrorStatus(null, "missing credentials");

                if (blockedUntil.HasValue && DateTime.Now < blockedUntil.Value)
                    return HttpErrorStatus(credentials.Email, 403);
                if (lastResult != null && DateTime.Now - lastFetchTime < TimeSpan.FromMinutes(15))
                    return lastResult;

                var result = FetchQuota(folder, token);
                lastResult = result;
                lastFetchTime = DateTime.Now;
                if (result.Error != null && result.Error.Contains("(403)"))
                    blockedUntil = lastFetchTime.AddHours(6);
                return result;
            }

            ProviderStatus FetchQuota(string folder, CancellationToken token)
            {
                if (credentials.NeedsRefresh())
                {
                    var result = oauth.Refresh(credentials, token);
                    if (!result.Success)
                    {
                        if (result.Error == "refresh network error (403)") return HttpErrorStatus(credentials.Email, 403);
                        if (result.Error == "refresh network error (429)") return HttpErrorStatus(credentials.Email, 429);
                        return ErrorStatus(credentials.Email, result.Error);
                    }
                    needsSave = true;
                }
                if (needsSave)
                {
                    try
                    {
                        credentials.Save(folder);
                        needsSave = false;
                    }
                    catch (Exception) { }
                }

                try
                {
                    var status = ErrorStatus(credentials.Email, null);
                    Fetcher.FetchGeminiQuota(status, credentials.AccessToken, quota, cloudCodeUrl, token);
                    return status;
                }
                catch (HttpException error) { return HttpErrorStatus(credentials.Email, error.Code); }
            }

            static ProviderStatus ErrorStatus(string email, string error)
            {
                return new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false, Account = email, Error = error };
            }

            static ProviderStatus HttpErrorStatus(string email, int code)
            {
                var status = ErrorStatus(email, "HTTP " + code);
                if (code == 403)
                    status.Error = L.T("Google menolak akses (403).", "Google refused access (403).");
                if (code == 429)
                {
                    status.RateLimited = true;
                    status.Error = L.T("Dibatasi server (429).", "Rate limited by the server (429).");
                }
                return status;
            }
        }

        public UsageDispatch(Control dispatcher)
        {
            this.dispatcher = dispatcher;
        }

        public ProviderStatus Fetch(WebAccount account)
        {
            var result = new TaskCompletionSource<ProviderStatus>();
            try
            {
                dispatcher.BeginInvoke((MethodInvoker)delegate { Dispatch(account, result); });
            }
            catch (InvalidOperationException)
            {
                return Error(account, 0, "closed");
            }

            try
            {
                int timeout = account.Service == "gemini" ? GeminiFetchTimeoutMs : Timeout.Infinite;
                if (!result.Task.Wait(timeout, stopping.Token)) return Error(account, 0, "timeout");
                return result.Task.Result;
            }
            catch (OperationCanceledException) { return Error(account, 0, "closed"); }
        }

        async void Dispatch(WebAccount account, TaskCompletionSource<ProviderStatus> result)
        {
            if (stopping.IsCancellationRequested || account.Removed.IsCancellationRequested || account.SigningIn)
            {
                result.TrySetResult(Error(account, 0, "closed"));
                return;
            }
            Task<ProviderStatus> fetch;
            if (running.TryGetValue(account, out fetch))
            {
                result.TrySetResult(await fetch);
                return;
            }
            fetch = account.Service == "gemini" ? FetchGemini(account, false) : FetchCli(account);
            running.Add(account, fetch);
            try { result.TrySetResult(await fetch); }
            finally { ForgetFetch(account, fetch); }
        }

        public Task<List<string>> GeminiCandidates()
        {
            if (geminiCandidates == null || (geminiCandidates.IsFaulted
                && geminiCandidates.Exception.GetBaseException() is FileNotFoundException))
            {
                geminiCandidates = Task.Run(() =>
                {
                    var scan = GeminiSecretScanner.Scan(stopping.Token);
                    return scan.Candidates;
                });
            }
            return geminiCandidates;
        }

        public async Task ForceGeminiFetch(WebAccount account)
        {
            await WaitForProfile(account);
            if (stopping.IsCancellationRequested || account.Removed.IsCancellationRequested) return;
            var fetch = FetchGemini(account, true);
            running[account] = fetch;
            try { await fetch; }
            finally { ForgetFetch(account, fetch); }
        }

        void ForgetFetch(WebAccount account, Task<ProviderStatus> fetch)
        {
            Task<ProviderStatus> current;
            if (running.TryGetValue(account, out current) && current == fetch) running.Remove(account);
        }

        async Task<ProviderStatus> FetchGemini(WebAccount account, bool force)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, account.Removed.Token))
            {
                deadline.CancelAfter(GeminiFetchTimeoutMs);
                try
                {
                    GeminiUsage usage;
                    if (force || !gemini.TryGetValue(account.Id, out usage))
                    {
                        usage = new GeminiUsage(new GeminiOAuth(null, stopping.Token), Fetcher.CloudCode, account);
                        gemini[account.Id] = usage;
                    }
                    return await Task.Run(() => ReadGemini(account, usage, deadline.Token));
                }
                catch (Exception)
                {
                    if (stopping.IsCancellationRequested || account.Removed.IsCancellationRequested)
                        return Error(account, 0, "closed");
                    return Error(account, 0, deadline.IsCancellationRequested ? "timeout" : "gemini");
                }
            }
        }

        static ProviderStatus ReadGemini(WebAccount account, GeminiUsage usage, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string folder = AccountStore.GeminiDirectory(account.Id);
            if (!Directory.Exists(folder)) return Error(account, 401, "gemini");
            CliProfile.RequirePrivate(folder);
            var status = usage.Fetch(folder, token);
            token.ThrowIfCancellationRequested();
            if (status.Error == "HTTP 401" || status.Error == "refresh network error (401)"
                || status.Error == "missing credentials")
                return Error(account, 401, "gemini");

            return status;
        }

        public async Task RevokeGemini(WebAccount account)
        {
            GeminiUsage usage;
            gemini.TryGetValue(account.Id, out usage);
            gemini.Remove(account.Id);
            string currentRefreshToken = usage == null ? null : usage.RefreshToken;
            if (stopping.IsCancellationRequested) return;
            var revoke = Task.Run(() =>
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
                {
                    timeout.CancelAfter(GeminiRevokeTimeoutMs);
                    try
                    {
                        string folder = AccountStore.GeminiDirectory(account.Id);
                        if (!Directory.Exists(folder)) return;
                        CliProfile.RequirePrivate(folder);
                        string refreshToken = currentRefreshToken;
                        if (refreshToken == null)
                        {
                            var store = GeminiTokenStore.Load(folder);
                            if (store == null) return;
                            refreshToken = store.RefreshToken;
                        }
                        new GeminiOAuth(null, timeout.Token).Revoke(refreshToken, timeout.Token);
                    }
                    catch (Exception) { }
                }
            });
            await Task.WhenAny(revoke, Task.Delay(GeminiRevokeTimeoutMs, stopping.Token));
        }

        async Task<ProviderStatus> FetchCli(WebAccount account)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token, account.Removed.Token))
            {
                deadline.CancelAfter(30000);
                try { return await Task.Run(() => CliUsage.Fetch(account, deadline.Token)); }
                catch (Exception)
                {
                    if (stopping.IsCancellationRequested || account.Removed.IsCancellationRequested)
                        return Error(account, 0, "closed");
                    return Error(account, 0, deadline.IsCancellationRequested ? "timeout" : "cli");
                }
            }
        }

        public async Task WaitForProfile(WebAccount account)
        {
            Task<ProviderStatus> fetch;
            if (running.TryGetValue(account, out fetch)) await fetch;
        }

        public async Task Stop()
        {
            stopping.Cancel();
            await Task.WhenAll(new List<Task<ProviderStatus>>(running.Values));
        }

        static bool UsageShape(Dictionary<string, object> usage, string service)
        {
            if (usage == null) return false;
            if (service == "claude")
                return usage.ContainsKey("five_hour") || usage.ContainsKey("seven_day") || usage.ContainsKey("limits");
            return usage.ContainsKey("rate_limit") || usage.ContainsKey("rate_limit_reset_credits");
        }

        public static ProviderStatus ParseFile(string path, string service)
        {
            if (service != "claude" && service != "chatgpt") throw new ArgumentException("invalid web service");
            string json;
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (var reader = new StreamReader(input))
            {
                if (input.Length > BodyLimit) throw new InvalidDataException("usage file is too large");
                json = reader.ReadToEnd();
            }
            var usage = Json.Parse(json) as Dictionary<string, object>;
            if (!UsageShape(usage, service)) throw new InvalidDataException("invalid usage JSON");
            return Parse(service, usage, null);
        }

        static ProviderStatus Parse(string service, object usage, object credits)
        {
            var status = service == "claude"
                ? new ProviderStatus { Name = "Claude", Accent = Fetcher.ClaudeColor }
                : new ProviderStatus { Name = "ChatGPT", Accent = Fetcher.GptColor };
            if (service == "claude") Fetcher.ParseClaudeUsage(usage, status);
            else Fetcher.ParseCodexUsage(usage, () => Fetcher.ParseCodexResetDetails(credits), status);
            return status;
        }

        public static ProviderStatus Error(WebAccount account, int code, string step)
        {
            string message = L.T("Gagal mengambil usage.", "Could not fetch usage.");
            switch (step)
            {
                case "timeout": message = L.T("Waktu pengambilan habis.", "Usage fetch timed out."); break;
                case "gemini-missing": message = L.T("agy belum terpasang.", "agy is not installed."); break;
                case "gemini-candidates": message = L.T("Kredensial Gemini tidak ditemukan di agy.", "Gemini credentials were not found in agy."); break;
                case "gemini": break;
                case "account": case "closed": case "cli": break;
                default: step = "cli"; break;
            }
            if (code == 429) message = L.T("Dibatasi server.", "Rate limited.");
            else if (code == 401 || code == 403)
                message = L.T("Silakan login ulang.", "Please sign in again.");
            return new ProviderStatus
            {
                Name = account.Provider.Title, Accent = account.Provider.Accent, Account = account.Email,
                FixedRows = account.Service != "gemini", RateLimited = code == 429,
                Error = account.Service == "gemini" ? message : message + " (" + code + ", " + step + ")"
            };
        }
    }
}
