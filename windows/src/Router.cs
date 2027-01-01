using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace UsageMonitor
{
    /// The OpenAI-compatible router entered by the user: Base URL and API key.
    /// The key is stored encrypted with Windows DPAPI (readable by this Windows user only).
    static class RouterConfig
    {
        public static string BaseUrl { get { return Settings.Get("RouterUrl") ?? ""; } }

        public static string ApiKey
        {
            get
            {
                try
                {
                    string v = Settings.Get("RouterKey");
                    if (string.IsNullOrEmpty(v)) return "";
                    return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(v), null, DataProtectionScope.CurrentUser));
                }
                catch { return ""; }
            }
        }

        public static bool Configured { get { return BaseUrl.Length > 0 && ApiKey.Length > 0; } }

        /// When the user last reset the balance bar (UTC, Unix seconds); 0 = never.
        public static long ResetAt
        {
            get { long v; return long.TryParse(Settings.Get("RouterResetAt"), out v) ? v : 0; }
        }

        public static long Now { get { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; } }

        /// Start the balance bar again from 0%, e.g. after a top up.
        public static void ResetBalanceBar() { Settings.Set("RouterResetAt", Now.ToString(CultureInfo.InvariantCulture)); }

        public static void Save(string url, string key)
        {
            if (url != BaseUrl || key != ApiKey) Settings.Set("RouterResetAt", "");
            Settings.Set("RouterUrl", url);
            Settings.Set("RouterKey", Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser)));
        }

        public static void Clear()
        {
            Settings.Write("RouterKey", "");
            Settings.Write("RouterUrl", "");
            Settings.Write("RouterResetAt", "");
        }

        /// "https://kenari.id/v1/" -> "https://kenari.id". Null when not usable.
        /// Plain http is only accepted for this computer, so the key never crosses a network unencrypted.
        public static string Normalize(string url)
        {
            Uri u;
            if (!Uri.TryCreate((url ?? "").Trim().TrimEnd('/'), UriKind.Absolute, out u)) return null;
            if (u.Scheme != Uri.UriSchemeHttps && !(u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)) return null;
            string s = u.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return s.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? s.Substring(0, s.Length - 3) : s;
        }

        static bool IsKenari(Uri u) { return u.Host == "kenari.id" || u.Host.EndsWith(".kenari.id"); }

        /// Card title: "Kenari", otherwise the host name of the router.
        public static string Title
        {
            get
            {
                Uri u;
                if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out u)) return "Router API";
                return IsKenari(u) ? "Kenari" : u.Host;
            }
        }
    }

    static partial class Fetcher
    {
        public static readonly Color RouterColor = Color.FromArgb(234, 179, 8);

        public static bool RouterInstalled() { return RouterConfig.Configured; }

        public static ProviderStatus FetchRouter()
        {
            return FetchRouter(RouterConfig.BaseUrl, RouterConfig.ApiKey);
        }

        /// The OpenAI API has no usage endpoint for API keys, so the adapter is chosen by router.
        public static ProviderStatus FetchRouter(string baseUrl, string key)
        {
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(key))
            {
                var none = NewRouterStatus();
                none.Error = L.T("Belum diatur. Klik kanan icon > Router API…", "Not set up. Right-click the icon > Router API…");
                return none;
            }
            Uri u;
            bool kenari = Uri.TryCreate(baseUrl, UriKind.Absolute, out u) && (u.Host == "kenari.id" || u.Host.EndsWith(".kenari.id"));
            return kenari ? FetchKenari(baseUrl, key) : FetchBilling(baseUrl, key);
        }

        static ProviderStatus NewRouterStatus()
        {
            return new ProviderStatus { Name = "Router", Accent = RouterColor, FixedRows = false };
        }

        static Dictionary<string, string> Bearer(string key)
        {
            var h = new Dictionary<string, string>();
            h["Authorization"] = "Bearer " + key;
            return h;
        }

        /// https://kenari.id/docs: account/quota (whole Rupiah), account/balance and usage (micro-Rupiah).
        static ProviderStatus FetchKenari(string baseUrl, string key)
        {
            var s = NewRouterStatus();
            try
            {
                var h = Bearer(key);
                // Restricted and shared keys get 403 on quota and balance
                bool limited = false;
                try
                {
                    object q = Json.Parse(Http.Get(baseUrl + "/v1/account/quota", h));
                    var plan = Json.Obj(q, "plan");
                    s.Plan = Json.Str(plan, "name");
                    var windows = Json.Obj(plan, "windows");
                    AddKenariWindow(s, Json.Obj(windows, "five_hour"), L.T("5 jam", "5 hours"));
                    AddKenariWindow(s, Json.Obj(windows, "week"), L.T("7 hari", "7 days"));
                    AddKenariWindow(s, Json.Obj(windows, "month"), L.T("30 hari", "30 days"));
                    // Subscription (the plan has quota windows) shows those only; pay as you go shows the balance bar
                    bool subscribed = s.MoreRows.Count > 0;
                    var coupon = Json.Obj(q, "coupon");
                    double? left = Json.Num(coupon, "remaining_rp"), used = Json.Num(coupon, "used_rp");
                    if (coupon != null && left.HasValue && used.HasValue && left.Value + used.Value > 0)
                    {
                        var w = new UsageWindow(L.T("Kupon", "Coupon"));
                        w.Percent = 100 * used.Value / (used.Value + left.Value);
                        w.ResetAt = ParseIso(Json.Str(coupon, "expires_at"));
                        s.MoreRows.Add(w);
                    }

                    long serverAhead;
                    object b = Json.Parse(Http.Get(baseUrl + "/v1/account/balance", h, out serverAhead));
                    double? available = Json.Num(b, "available_micro_idr");
                    if (available.HasValue)
                    {
                        if (subscribed) s.Infos.Add(L.T("Saldo: ", "Balance: ") + Rupiah(available.Value / 1e6));
                        else AddKenariBalance(s, baseUrl, h, available.Value / 1e6, serverAhead);
                    }
                }
                catch (HttpException ex)
                {
                    if (ex.Code != 403) throw;
                    limited = true;
                }

                if (limited) s.Infos.Add(L.T("Key dibatasi: saldo & kuota tidak tersedia", "Restricted key: no balance or quota"));
            }
            catch (HttpException ex) { RouterError(s, ex); }
            catch (Exception ex) { s.Error = ex.Message; }
            return s;
        }

        static void AddKenariWindow(ProviderStatus s, Dictionary<string, object> o, string label)
        {
            if (o == null) return;
            var w = new UsageWindow(label);
            double? frac = Json.Num(o, "used_frac");
            if (frac.HasValue) w.Percent = frac.Value * 100;
            w.ResetAt = ParseIso(Json.Str(o, "resets_at"));
            s.MoreRows.Add(w);
        }

        /// Balance bar: 100% = what is left + what was already paid from the balance.
        /// The API only reports what is left, so the spending comes from the usage history (366 days at most).
        static void AddKenariBalance(ProviderStatus s, string baseUrl, Dictionary<string, string> h, double left, long serverAhead)
        {
            long now = RouterConfig.Now, reset = RouterConfig.ResetAt;
            bool sinceReset = reset > now - 365 * 86400 && reset <= now;
            // The server rejects a start after its own "now" (HTTP 400), even by a second: use its clock
            long end = now + serverAhead;
            long start = sinceReset ? Math.Min(reset + serverAhead, end) : end - 365 * 86400;
            object root = Json.Parse(Http.Get(baseUrl + "/v1/usage?start=" + start + "&end=" + end, h));
            double used = (Json.Num(Json.Obj(root, "total"), "cost_micro_idr") ?? 0) / 1e6;
            if (used + left > 0)
            {
                var w = new UsageWindow(L.T("Saldo", "Balance"));
                w.Percent = 100 * used / (used + left);
                s.MoreRows.Add(w);
            }
            s.Infos.Add(L.T("Terpakai ", "Used ") + Rupiah(used) + L.T(" dari ", " of ") + Rupiah(used + left)
                        + L.T(" · sisa ", " · left ") + Rupiah(left));
            if (sinceReset)
                s.Infos.Add(L.T("Dihitung sejak reset ", "Counted since reset on ") + FromUnixMs(reset * 1000.0).ToString(L.Id ? "d MMM HH':'mm" : "MMM d HH':'mm", L.Culture));
            s.CanReset = true;
        }

        static string Rupiah(double v) { return "Rp " + v.ToString("N0", L.Culture); }

        /// Routers that copy OpenAI's old billing endpoints (e.g. One API / New API).
        static ProviderStatus FetchBilling(string baseUrl, string key)
        {
            var s = NewRouterStatus();
            try
            {
                var h = Bearer(key);
                object sub = Json.Parse(Http.Get(baseUrl + "/v1/dashboard/billing/subscription", h));
                string range = "?start_date=" + DateTime.UtcNow.AddDays(-99).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                               + "&end_date=" + DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                double? cents = Json.Num(Json.Parse(Http.Get(baseUrl + "/v1/dashboard/billing/usage" + range, h)), "total_usage");
                if (!cents.HasValue) throw new Exception(Unsupported());
                double used = cents.Value / 100;
                double? limit = Json.Num(sub, "hard_limit_usd");
                if (limit.HasValue && limit.Value > 0 && limit.Value < 100000000) // 100000000 = unlimited key
                {
                    var w = new UsageWindow(L.T("Kuota", "Quota"));
                    w.Percent = 100 * used / limit.Value;
                    s.MoreRows.Add(w);
                    s.Infos.Add(L.T("Terpakai ", "Used ") + Dollar(used) + L.T(" dari ", " of ") + Dollar(limit.Value));
                }
                else s.Infos.Add(L.T("Terpakai ", "Used ") + Dollar(used) + L.T(" · tanpa batas", " · no limit"));
            }
            catch (HttpException ex)
            {
                if (ex.Code == 404) s.Error = Unsupported(); else RouterError(s, ex);
            }
            catch (ArgumentException) { s.Error = Unsupported(); }           // not JSON
            catch (InvalidOperationException) { s.Error = Unsupported(); }
            catch (Exception ex) { s.Error = ex.Message; }
            return s;
        }

        static string Dollar(double v) { return "$" + v.ToString("0.00", CultureInfo.InvariantCulture); }

        static string Unsupported()
        {
            return L.T("Router ini tidak menyediakan cek usage yang dikenali.", "This router has no usage endpoint that is supported.");
        }

        static void RouterError(ProviderStatus s, HttpException ex)
        {
            s.RateLimited = ex.Code == 429;
            s.Error = ex.Code == 429 ? L.T("Dibatasi server (429). Dicoba lagi otomatis.", "Rate limited by the server (429). Retrying automatically.")
                : ex.Code == 401 || ex.Code == 403 ? L.T("API Key ditolak (", "API key rejected (") + ex.Code + ")."
                : "HTTP " + ex.Code + ": " + ex.Message;
        }
    }
}
