using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace UsageMonitor
{
    static class CliUsage
    {
        public static string SignInAgain { get { return L.T("Silakan login ulang.", "Please sign in again."); } }

        public static ProviderStatus Fetch(WebAccount account, CancellationToken stopping)
        {
            string folder = AccountStore.CliDirectory(account.Id);
            if (!Directory.Exists(folder)) return UsageDispatch.Error(account, 401, "account");
            CliProfile.RequirePrivate(folder);
            ProviderStatus result = account.Service == "claude"
                ? Fetcher.FetchClaude(folder, expires => RefreshClaude(folder, stopping))
                : CliProcess.Run(account.Service, folder, CodexAppServer.Arguments, stopping, job =>
                {
                    var server = new CodexAppServer(job);
                    object identity = server.Call("account/read", new { refreshToken = false });
                    if (!object.Equals(Json.Get(Json.Get(identity, "account"), "type"), "chatgpt"))
                        return UsageDispatch.Error(account, 401, "account");
                    object limits = server.Call("account/rateLimits/read", new { excludeResetCreditDetails = true });
                    return ParseCodex(identity, limits);
                });
            result.Account = WebAccount.ValidEmail(result.Account) ?? account.Email;
            return result;
        }

        static object RefreshClaude(string folder, CancellationToken stopping)
        {
            try
            {
                CliProcess.Run("claude", folder, "auth status", stopping, job =>
                {
                    CliProcess.Drain(job.Output);
                    return true;
                });
            }
            catch (Exception)
            {
                stopping.ThrowIfCancellationRequested();
            }
            string path = AccountPaths.Child(folder, CliLogin.ClaudeCredentials);
            return File.Exists(path) ? CliProfile.ReadJson(folder, CliLogin.ClaudeCredentials) : null;
        }

        public static ProviderStatus ParseCodex(object identity, object limits)
        {
            object account = Json.Obj(identity, "account");
            object snapshot = Json.Obj(Json.Obj(limits, "rateLimitsByLimitId"), "codex") ?? Json.Obj(limits, "rateLimits");
            if (snapshot == null) throw new InvalidDataException("cli rate limits missing");
            var windows = new Dictionary<string, object>();
            MapWindow(windows, "primary_window", Json.Obj(snapshot, "primary"));
            MapWindow(windows, "secondary_window", Json.Obj(snapshot, "secondary"));
            string plan = Json.Get(account, "planType") as string ?? Json.Get(snapshot, "planType") as string;
            if (plan != null && (plan.Length > 48 || Array.Exists(plan.ToCharArray(), char.IsControl))) plan = null;
            var usage = new Dictionary<string, object>
            {
                { "plan_type", plan }, { "email", WebAccount.ValidEmail(Json.Get(account, "email") as string) },
                { "rate_limit", windows }
            };
            double? available = Number(Json.Get(limits, "rateLimitResetCredits"), "availableCount", int.MaxValue);
            if (available.HasValue)
                usage["rate_limit_reset_credits"] = new Dictionary<string, object> { { "available_count", available.Value } };
            var result = new ProviderStatus { Name = "ChatGPT", Accent = Fetcher.GptColor };
            Fetcher.ParseCodexUsage(usage, null, result);
            return result;
        }

        static void MapWindow(Dictionary<string, object> windows, string name, object window)
        {
            if (window == null) return;
            double? duration = Number(window, "windowDurationMins", int.MaxValue);
            windows[name] = new Dictionary<string, object>
            {
                { "limit_window_seconds", duration * 60 }, { "used_percent", Number(window, "usedPercent", 100) },
                { "reset_at", Number(window, "resetsAt", 253402214400) }
            };
        }

        static double? Number(object data, string name, double maximum)
        {
            object raw = Json.Get(data, name);
            if (!(raw is int || raw is long || raw is decimal || raw is double)) return null;
            double? value = Json.Num(data, name);
            return value >= 0 && value <= maximum ? value : null;
        }
    }
}
