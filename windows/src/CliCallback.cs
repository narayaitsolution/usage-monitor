using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UsageMonitor
{
    sealed class CliAddressException : FormatException
    {
        public CliAddressException(string message) : base(message) { }
    }

    sealed class CliCallback
    {
        public const int MaxInput = 8192;
        public const int CodexPort = 1455;
        static readonly Regex valuePattern = new Regex(@"\A[A-Za-z0-9._~+/-]{1,2048}={0,2}\z", RegexOptions.CultureInvariant);
        static readonly Regex opaqueQuery = new Regex(@"\A\?[A-Za-z0-9._~-]{16,512}\z", RegexOptions.CultureInvariant);
        readonly Uri redirect;
        readonly string state;
        readonly bool codex;
        public readonly Uri SignInUrl;
        public int? Port { get { return redirect == null ? (int?)null : redirect.Port; } }

        public CliCallback(string address, bool codex)
        {
            this.codex = codex;
            Uri signIn, destination;
            Dictionary<string, string> query;
            string redirectAddress, expectedState;
            if (!TryUri(address, out signIn) || !SecureHost(signIn) || signIn.Fragment.Length != 0)
                throw new CliAddressException("invalid cli sign-in origin");
            SignInUrl = signIn;
            // Claude's opaque links leave the callback and state inside the CLI session.
            if (!codex && signIn.IdnHost == "claude.ai" && signIn.AbsolutePath == "/oauth/authorize"
                && signIn.Fragment.Length == 0 && opaqueQuery.IsMatch(signIn.Query)) return;
            if (!Query(signIn, out query)) throw new CliAddressException("invalid cli sign-in parameters");
            if (!query.TryGetValue("redirect_uri", out redirectAddress))
                throw new CliAddressException("missing cli sign-in redirect");
            if (!TryUri(redirectAddress, out destination))
                throw new CliAddressException("invalid cli sign-in redirect");
            if (destination.Query.Length != 0 || destination.Fragment.Length != 0)
                throw new CliAddressException("unexpected cli sign-in redirect parameters");
            if (!query.TryGetValue("state", out expectedState) || !valuePattern.IsMatch(expectedState))
                throw new CliAddressException("invalid cli sign-in state");
            if (codex ? !Loopback(destination) || destination.Port != CodexPort || destination.AbsolutePath != "/auth/callback"
                      : !SecureHost(destination) && !Loopback(destination))
                throw new CliAddressException("unrecognized cli sign-in redirect");
            redirect = destination;
            state = expectedState;
        }

        public string Validate(string input)
        {
            if (!SafeText(input)) return null;
            string code, suppliedState;
            Uri pasted;
            if (!codex && input.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                int separator = input.IndexOf('#');
                code = separator < 0 ? input : input.Substring(0, separator);
                suppliedState = separator < 0 ? state : input.Substring(separator + 1);
            }
            else
            {
                Dictionary<string, string> query;
                if (!TryUri(input, out pasted) || pasted.Fragment.Length != 0 || !MatchesRedirect(input, pasted)
                    || !Query(pasted, out query) || !query.TryGetValue("code", out code)
                    || !query.TryGetValue("state", out suppliedState)) return null;
            }
            if (!valuePattern.IsMatch(code)) return null;
            if (state != null && !string.Equals(suppliedState, state, StringComparison.Ordinal)) return null;
            if (state == null && suppliedState != null && !valuePattern.IsMatch(suppliedState)) return null;
            if (suppliedState == null) return code;
            if (!codex) return code + "#" + suppliedState;
            var callback = new UriBuilder(redirect) { Host = "127.0.0.1", Query = "code=" + Uri.EscapeDataString(code)
                + "&state=" + Uri.EscapeDataString(state) };
            return callback.Uri.AbsoluteUri;
        }

        bool MatchesRedirect(string input, Uri pasted)
        {
            if (redirect == null)
                return (pasted.IdnHost == "platform.claude.com" || pasted.IdnHost == "console.anthropic.com"
                        || pasted.IdnHost == "claude.ai" || pasted.IdnHost == "claude.com")
                    && SecureHost(pasted) && OriginalPath(input, "/oauth/code/callback");
            return pasted.Scheme == redirect.Scheme && pasted.Port == redirect.Port
                && pasted.AbsolutePath == redirect.AbsolutePath && OriginalPath(input, redirect.AbsolutePath)
                && (Loopback(redirect) ? LiteralLoopback(input, pasted) : pasted.IdnHost == redirect.IdnHost);
        }

        static bool LiteralLoopback(string input, Uri address)
        {
            if (!Loopback(address)) return false;
            int start = input.IndexOf("://", StringComparison.Ordinal) + 3;
            int end = input.IndexOf('/', start);
            string authority = input.Substring(start, end - start);
            int portSeparator = authority.IndexOf(':');
            string host = portSeparator < 0 ? authority : authority.Substring(0, portSeparator);
            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
        }

        static bool OriginalPath(string input, string path)
        {
            int start = input.IndexOf('/', input.IndexOf("://", StringComparison.Ordinal) + 3);
            int end = input.IndexOf('?');
            return start >= 0 && end > start && input.Substring(start, end - start) == path;
        }

        static bool SafeText(string input)
        {
            if (string.IsNullOrEmpty(input) || input.Length > MaxInput) return false;
            foreach (char character in input)
                if (char.IsWhiteSpace(character) || char.IsControl(character)) return false;
            return true;
        }

        static bool TryUri(string input, out Uri address)
        {
            address = null;
            return SafeText(input) && input.IndexOf('\\') < 0 && Uri.TryCreate(input, UriKind.Absolute, out address)
                && address.UserInfo.Length == 0 && address.IsWellFormedOriginalString();
        }

        static bool Loopback(Uri address)
        {
            return address.Scheme == Uri.UriSchemeHttp && (address.IdnHost == "localhost" || address.IdnHost == "127.0.0.1");
        }

        static bool SecureHost(Uri address)
        {
            if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort) return false;
            switch (address.IdnHost)
            {
                case "auth.openai.com": case "chatgpt.com": case "claude.ai": case "claude.com":
                case "platform.claude.com": case "console.anthropic.com": return true;
                default: return false;
            }
        }

        static bool Query(Uri address, out Dictionary<string, string> query)
        {
            query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string part in address.Query.TrimStart('?').Split('&'))
            {
                int separator = part.IndexOf('=');
                string key = Uri.UnescapeDataString(separator < 0 ? part : part.Substring(0, separator));
                if (key != "redirect_uri" && key != "state" && key != "code") continue;
                if (separator < 0) return false;
                if (query.ContainsKey(key)) return false;
                query.Add(key, Uri.UnescapeDataString(part.Substring(separator + 1)));
            }
            return true;
        }
    }
}
