using System;
using System.Collections.Generic;
using System.Threading;

namespace UsageMonitor
{
    sealed class GeminiQuotaCache : Fetcher.IAntigravityCache
    {
        public string Project { get; set; }
        public string Plan { get; set; }
        public string ForAccount { get; set; }
    }

    sealed class GeminiAccountState
    {
        readonly GeminiQuotaCache cache = new GeminiQuotaCache();
        readonly object lockObj = new object();
        readonly object refreshLock = new object();
        readonly string cloudCodeUrl;
        ProviderStatus lastResult;
        DateTime lastFetchTime;
        DateTime? blockedUntil;

        public GeminiAccountState() : this(Fetcher.CloudCode) { }

        public GeminiAccountState(string cloudCodeUrl)
        {
            this.cloudCodeUrl = cloudCodeUrl;
        }

        public ProviderStatus Fetch(GeminiOAuth oauth, GeminiTokenStore store, string folder, CancellationToken stopping)
        {
            lock (lockObj)
            {
                if (blockedUntil.HasValue && DateTime.Now < blockedUntil.Value)
                    return BlockedStatus(store.Email);
                if (lastResult != null && (DateTime.Now - lastFetchTime).TotalMinutes < 15)
                    return lastResult;
            }

            stopping.ThrowIfCancellationRequested();
            ProviderStatus result;
            try
            {
                result = DoFetch(oauth, store, folder, stopping);
            }
            catch (HttpException ex)
            {
                result = HttpErrorStatus(ex, store.Email);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result = new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false, Account = store.Email, Error = ex.Message };
            }

            lock (lockObj)
            {
                lastResult = result;
                lastFetchTime = DateTime.Now;
                if (Is403(result))
                    blockedUntil = DateTime.Now.AddHours(6);
            }
            return result;
        }

        public ProviderStatus ForceFetch(GeminiOAuth oauth, GeminiTokenStore store, string folder, CancellationToken stopping)
        {
            lock (lockObj)
            {
                lastResult = null;
                blockedUntil = null;
            }
            return Fetch(oauth, store, folder, stopping);
        }

        ProviderStatus DoFetch(GeminiOAuth oauth, GeminiTokenStore store, string folder, CancellationToken stopping)
        {
            var s = new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false };
            s.Account = store.Email;

            if (store.NeedsRefresh())
            {
                lock (refreshLock)
                {
                    if (store.NeedsRefresh())
                    {
                        var refreshResult = oauth.Refresh(store, stopping);
                        if (refreshResult.SignInAgain)
                            return new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false, Account = store.Email, Error = refreshResult.Error };
                        if (!refreshResult.Success && refreshResult.Error != null)
                            return new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false, Account = store.Email, Error = refreshResult.Error };
                        if (folder != null) store.Save(folder);
                    }
                }
            }

            Fetcher.FetchAntigravityQuota(s, store.AccessToken, store.Email, cache, cloudCodeUrl);
            return s;
        }

        static bool Is403(ProviderStatus s)
        {
            return s.Error != null && s.Error.Contains("403");
        }

        static ProviderStatus HttpErrorStatus(HttpException ex, string email)
        {
            var s = new ProviderStatus { Name = "Gemini", Accent = Fetcher.GeminiColor, FixedRows = false, Account = email };
            s.RateLimited = ex.Code == 429;
            if (ex.Code == 429)
                s.Error = L.T("Dibatasi server (429).", "Rate limited by the server (429).");
            else if (ex.Code == 403)
                s.Error = L.T("Google menolak akses (403).", "Google refused access (403).");
            else
                s.Error = "HTTP " + ex.Code;
            return s;
        }

        static ProviderStatus BlockedStatus(string email)
        {
            return new ProviderStatus
            {
                Name = "Gemini",
                Accent = Fetcher.GeminiColor,
                FixedRows = false,
                Account = email,
                Error = L.T("Google menolak akses (403).", "Google refused access (403).")
            };
        }
    }
}
