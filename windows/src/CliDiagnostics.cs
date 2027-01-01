using System;
using System.Globalization;
using System.IO;
using System.Threading;

namespace UsageMonitor
{
    static class CliDiagnostics
    {
        public static void Login(string service, string output)
        {
            string root = Path.GetDirectoryName(Path.GetFullPath(output));
            string folder = AccountPaths.Child(root, "cli-login-test-" + Guid.NewGuid().ToString("N"));
            CliCallback callback = null;
            string report;
            try
            {
                if (service != "claude" && service != "chatgpt") throw new ArgumentException("invalid service");
                CliProfile.Create(folder);
                using (var deadline = new CancellationTokenSource(30000))
                {
                    CliLogin.Run(null, service, folder, deadline.Token, (address, submit) =>
                    {
                        callback = address;
                        return false;
                    });
                }
                if (callback == null) throw new InvalidDataException("sign-in url missing");
                report = "host=" + callback.SignInUrl.IdnHost + " redirect-port="
                    + (callback.Port.HasValue ? callback.Port.Value.ToString(CultureInfo.InvariantCulture) : "unknown");
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                report = error is CliPortBusyException ? "error: local port 1455 is in use"
                    : "error: " + (error is CliAddressException ? error.Message : error.GetType().Name);
            }
            if (!AccountPaths.DeleteProfile(() => AccountPaths.Child(root, Path.GetFileName(folder))).GetAwaiter().GetResult()
                || Directory.Exists(folder))
            {
                Environment.ExitCode = 1;
                report = "error: cli profile still exists";
            }
            File.WriteAllText(output, report + Environment.NewLine);
        }

        public static void Offline(string output)
        {
            string report;
            try
            {
                Paste();
                RateLimits();
                report = "paste validation: PASS\r\nrate-limit schema sample: PASS";
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                report = "error: " + error.Message;
            }
            File.WriteAllText(output, report + Environment.NewLine);
        }

        static void Paste()
        {
            const string query = "?code=example-code&state=example-state";
            const string address = "http://localhost:1455/auth/callback";
            var codex = new CliCallback("https://auth.openai.com/oauth/authorize?state=example-state"
                + "&redirect_uri=" + Uri.EscapeDataString(address), true);
            Require(codex.Validate(address + query) == "http://127.0.0.1:1455/auth/callback" + query, "codex valid");
            Require(codex.Validate(address.Replace("localhost", "example.com") + query) == null, "codex wrong host");
            Require(codex.Validate(address.Replace("localhost", "127.1") + query) == null, "codex abbreviated loopback");
            Require(codex.Validate(address.Replace("1455", "1456") + query) == null, "codex wrong port");
            Require(codex.Validate(address.Replace("callback", "other") + query) == null, "codex wrong path");
            Require(codex.Validate(address.Replace("http:", "https:") + query) == null, "codex wrong scheme");
            Require(codex.Validate(address + query.Replace("example-state", "wrong")) == null, "codex wrong state");
            Require(codex.Validate(address + query + "&state=example-state") == null, "codex duplicate state");
            Require(codex.Validate(address + query + "\n") == null, "codex newline");
            Require(codex.Validate(new string('x', CliCallback.MaxInput + 1)) == null, "codex too long");
            const string claudeRedirect = "https://platform.claude.com/oauth/code/callback";
            var claude = new CliCallback("https://claude.ai/oauth/authorize?state=example-state"
                + "&redirect_uri=" + Uri.EscapeDataString(claudeRedirect), false);
            const string code = "example-code#example-state";
            Require(claude.Validate("example-code") == code, "claude bare code");
            Require(claude.Validate(code) == code, "claude code and state");
            Require(claude.Validate(claudeRedirect + query) == code, "claude callback");
            Require(claude.Validate(claudeRedirect.Replace("platform.claude.com", "claude.ai") + query) == null, "claude wrong host");
            Require(claude.Validate(claudeRedirect.Replace("callback", "other") + query) == null, "claude wrong path");
            Require(claude.Validate(claudeRedirect.Replace(".com/", ".com:1234/") + query) == null, "claude wrong port");
            Require(claude.Validate("example-code#wrong") == null, "claude wrong state");
            Require(claude.Validate("example-code\r\nextra") == null, "claude newline");
            Require(claude.Validate(new string('x', 2052)) == null, "claude code too long");
            Require(claude.Validate("example;code") == null, "claude character set");
            var opaque = new CliCallback("https://claude.ai/oauth/authorize?0123456789abcdefghijklmnop", false);
            Require(opaque.Validate("example-code") == "example-code", "claude opaque bare code");
            Require(opaque.Validate(claudeRedirect + query) == code, "claude opaque callback");
            Require(opaque.Validate(claudeRedirect + "?code=example-code") == null, "claude opaque callback without state");
        }

        static void RateLimits()
        {
            var identity = Json.Parse(@"{""account"":{""type"":""chatgpt"",""email"":""example@example.com"",
                ""planType"":""plus"",""workspaceName"":null},""userId"":null,""requiresOpenaiAuth"":true}");
            var limits = Json.Parse(@"{""rateLimits"":{""primary"":null,""secondary"":null},
                ""rateLimitsByLimitId"":{""codex"":{""limitId"":""codex"",""limitName"":null,""normalModelSlug"":null,
                ""primary"":{""usedPercent"":25,""windowDurationMins"":300,""resetsAt"":1798761600},
                ""secondary"":{""usedPercent"":71,""windowDurationMins"":10080,""resetsAt"":1799366400},
                ""credits"":null,""individualLimit"":null,""spendControlReached"":null,""planType"":""plus"",
                ""rateLimitReachedType"":null}},""rateLimitResetCredits"":{""availableCount"":2,""credits"":null},
                ""accountId"":null,""rateLimitUpsell"":null,""ordinaryUsageAllowed"":true}");
            var status = CliUsage.ParseCodex(identity, limits);
            var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Require(status.Five.Percent == 25 && status.Week.Percent == 71, "rate-limit percentages");
            Require(status.Five.ResetAt == epoch.AddSeconds(1798761600).ToLocalTime()
                && status.Week.ResetAt == epoch.AddSeconds(1799366400).ToLocalTime(), "rate-limit resets");
            Require(status.Account == "example@example.com" && status.Plan == "plus" && status.Infos.Count == 1, "rate-limit metadata");
        }

        static void Require(bool condition, string scenario)
        {
            if (!condition) throw new InvalidDataException(scenario);
        }
    }
}
