using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace UsageMonitor
{
    class GeminiOAuthResult
    {
        public string RefreshToken;
        public string AccessToken;
        public DateTime Expiry;
        public string ClientSecret;
        public string Email;
        public string Error;
    }

    struct GeminiRefreshResult
    {
        public bool Success;
        public bool SignInAgain;
        public string Error;
    }

    sealed class GeminiOAuth
    {
        const string ClientId = "1071006060591-tmhssin2h21lcre235vtolojh4g403ep.apps.googleusercontent.com";
        const string ProdAuthBaseUrl = "https://accounts.google.com/o/oauth2/v2/auth";
        const string ProdTokenUrl = "https://oauth2.googleapis.com/token";
        const string ProdUserInfoUrl = "https://www.googleapis.com/oauth2/v2/userinfo";
        const string ProdRevokeUrl = "https://oauth2.googleapis.com/revoke";
        const string RedirectPath = "/oauth-callback";
        const int SignInTimeoutMs = 600000;
        const int MaxRequestBytes = 8192;
        const int RejectedCallbackDelayMs = 50;
        const int CallbackRequestTimeoutMs = 2000;

        static readonly string[] Scopes =
        {
            RequiredScope,
            "https://www.googleapis.com/auth/userinfo.email",
            "https://www.googleapis.com/auth/userinfo.profile",
            "https://www.googleapis.com/auth/cclog",
            "https://www.googleapis.com/auth/experimentsandconfigs"
        };

        public const string RequiredScope = "https://www.googleapis.com/auth/cloud-platform";

        readonly List<string> secretCandidates;
        readonly CancellationToken stopping;
        readonly string tokenUrl;
        readonly string userInfoUrl;
        readonly string revokeUrl;

        public string AuthBaseUrl { get { return ProdAuthBaseUrl; } }
        public string TokenUrl { get { return tokenUrl; } }
        public string UserInfoUrl { get { return userInfoUrl; } }
        public string RevokeUrl { get { return revokeUrl; } }

        public GeminiOAuth(List<string> secretCandidates, CancellationToken stopping)
            : this(secretCandidates, stopping, ProdTokenUrl, ProdUserInfoUrl, ProdRevokeUrl)
        {
        }

        public GeminiOAuth(List<string> secretCandidates, CancellationToken stopping,
            string tokenUrl, string userInfoUrl, string revokeUrl)
        {
            this.secretCandidates = secretCandidates;
            this.stopping = stopping;
            this.tokenUrl = tokenUrl;
            this.userInfoUrl = userInfoUrl;
            this.revokeUrl = revokeUrl;
        }

        public string BuildAuthUrl(string redirectUri, string state, string codeChallenge)
        {
            var parameters = new StringBuilder();
            AppendParam(parameters, "client_id", ClientId);
            AppendParam(parameters, "redirect_uri", redirectUri);
            AppendParam(parameters, "response_type", "code");
            AppendParam(parameters, "scope", string.Join(" ", Scopes));
            AppendParam(parameters, "access_type", "offline");
            AppendParam(parameters, "prompt", "consent select_account");
            AppendParam(parameters, "state", state);
            AppendParam(parameters, "code_challenge", codeChallenge);
            AppendParam(parameters, "code_challenge_method", "S256");
            return AuthBaseUrl + "?" + parameters.ToString();
        }

        public GeminiOAuthResult SignIn(out int port)
        {
            string authUrl;
            return SignIn(out port, out authUrl);
        }

        public GeminiOAuthResult SignIn(out int port, out string authUrl)
        {
            var session = PrepareSignIn();
            port = session.RedirectPort;
            authUrl = session.AuthUrl;
            try
            {
                var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeoutCts.CancelAfter(SignInTimeoutMs);
                using (timeoutCts)
                {
                    return AcceptCallback(session, timeoutCts.Token);
                }
            }
            finally
            {
                CloseSession(session);
            }
        }

        public GeminiOAuthResult SignInFromPasted(string pastedUrl, out int port)
        {
            string authUrl;
            return SignInFromPasted(pastedUrl, out port, out authUrl);
        }

        public GeminiOAuthResult SignInFromPasted(string pastedUrl, out int port, out string authUrl)
        {
            var session = PrepareSignIn();
            port = session.RedirectPort;
            authUrl = session.AuthUrl;
            try
            {
                return CompleteFromPaste(session, pastedUrl);
            }
            finally
            {
                CloseSession(session);
            }
        }

        public GeminiOAuthResult CompleteFromPaste(SignInSession session, string pastedUrl)
        {
            string prefix = session.RedirectUri + "?";
            if (string.IsNullOrEmpty(pastedUrl) || pastedUrl.Length > MaxRequestBytes
                || !pastedUrl.StartsWith(prefix, StringComparison.Ordinal))
                return new GeminiOAuthResult { Error = "callback address mismatch" };

            string code;
            string error = ReadCallback(pastedUrl.Substring(prefix.Length), session, out code);
            if (error != null)
            {
                if (IsTerminalCallback(error)) CloseSession(session);
                return new GeminiOAuthResult { Error = error };
            }
            CloseSession(session);
            return ExchangeAndUserInfo(code, session, stopping);
        }

        internal static void CloseSession(SignInSession session)
        {
            foreach (var listener in session.Listeners)
            {
                listener.Stop();
            }
            session.Listeners.Clear();
        }

        public sealed class SignInSession
        {
            public readonly List<TcpListener> Listeners = new List<TcpListener>();
            public string AuthUrl;
            public string State;
            public string Verifier;
            public int RedirectPort;
            public string RedirectPath;
            public string RedirectUri;
            public string RedirectHost;
        }

        public SignInSession PrepareSignIn()
        {
            var session = new SignInSession();
            string state = RandomState();
            string verifier = RandomState();
            string challenge = CodeChallengeS256(verifier);

            BindListeners(session);
            session.RedirectUri = "http://" + session.RedirectHost + ":" + session.RedirectPort + RedirectPath;
            session.AuthUrl = BuildAuthUrl(session.RedirectUri, state, challenge);
            session.State = state;
            session.Verifier = verifier;
            session.RedirectPath = RedirectPath;
            return session;
        }

        static void BindListeners(SignInSession session)
        {
            var ipv4 = StartListener(IPAddress.Loopback, session.RedirectPort);
            session.Listeners.Add(ipv4);
            session.RedirectPort = ((IPEndPoint)ipv4.LocalEndpoint).Port;
            if (session.RedirectHost == "127.0.0.1") return;
            try
            {
                session.Listeners.Add(StartListener(IPAddress.IPv6Loopback, session.RedirectPort));
                session.RedirectHost = "localhost";
            }
            catch (SocketException)
            {
                if (session.RedirectHost == null)
                    session.RedirectHost = "127.0.0.1";
                else
                {
                    CloseSession(session);
                    throw;
                }
            }
        }

        static TcpListener StartListener(IPAddress address, int port)
        {
            var listener = new TcpListener(address, port);
            try
            {
                listener.ExclusiveAddressUse = true;
                listener.Start();
                return listener;
            }
            catch
            {
                listener.Stop();
                throw;
            }
        }

        internal GeminiOAuthResult AcceptCallback(SignInSession session, CancellationToken token)
        {
            string code = null;
            string error = null;
            if (token.IsCancellationRequested)
            {
                CloseSession(session);
                return CallbackStopped();
            }

            // The form cancels the current wait before trying a pasted URL.
            if (session.Listeners.Count == 0) BindListeners(session);
            var listeners = session.Listeners.ToArray();
            var accepts = new IAsyncResult[listeners.Length];
            var handles = new WaitHandle[listeners.Length + 1];
            handles[0] = token.WaitHandle;
            try
            {
                for (int index = 0; index < listeners.Length; index++)
                    ArmAccept(listeners, accepts, handles, index);

                while (!token.IsCancellationRequested)
                {
                    int ready = WaitHandle.WaitAny(handles);
                    if (ready == 0) break;
                    try
                    {
                        using (var client = listeners[ready - 1].EndAcceptTcpClient(accepts[ready - 1]))
                            error = HandleCallback(client, session, token, out code);
                    }
                    catch (SocketException) { }
                    finally
                    {
                        accepts[ready - 1] = null;
                        handles[ready].Dispose();
                    }
                    if (code != null || error != null) break;
                    if (token.WaitHandle.WaitOne(RejectedCallbackDelayMs)) break;
                    ArmAccept(listeners, accepts, handles, ready - 1);
                }
            }
            finally
            {
                CloseSession(session);
                for (int index = 0; index < accepts.Length; index++)
                {
                    if (accepts[index] == null) continue;
                    try { listeners[index].EndAcceptTcpClient(accepts[index]).Close(); }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                    finally { handles[index + 1].Dispose(); }
                }
            }
            if (token.IsCancellationRequested) return CallbackStopped();
            if (error != null) return new GeminiOAuthResult { Error = error };
            return ExchangeAndUserInfo(code, session, stopping);
        }

        GeminiOAuthResult CallbackStopped()
        {
            return new GeminiOAuthResult { Error = stopping.IsCancellationRequested ? "cancelled" : "timeout" };
        }

        static void ArmAccept(TcpListener[] listeners, IAsyncResult[] accepts, WaitHandle[] handles, int index)
        {
            accepts[index] = listeners[index].BeginAcceptTcpClient(null, null);
            handles[index + 1] = accepts[index].AsyncWaitHandle;
        }

        string HandleCallback(TcpClient client, SignInSession session, CancellationToken token, out string code)
        {
            code = null;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (deadline.Token.Register(client.Close))
            {
                deadline.CancelAfter(CallbackRequestTimeoutMs);
                try
                {
                    return HandleCallbackRequest(client.GetStream(), session, out code);
                }
                catch (IOException) { return null; }
                catch (ObjectDisposedException) { return null; }
                catch (InvalidOperationException) { return null; }
            }
        }

        string HandleCallbackRequest(NetworkStream stream, SignInSession session, out string code)
        {
            code = null;
            string request = ReadRequest(stream);
            if (request == null) return null;
            int lineEnd = request.IndexOf("\r\n", StringComparison.Ordinal);
            string[] parts = request.Substring(0, lineEnd).Split(' ');
            if (parts.Length != 3 || (parts[2] != "HTTP/1.1" && parts[2] != "HTTP/1.0"))
            {
                SendResponse(stream, 400, "Bad Request");
                return null;
            }
            if (parts[0] != "GET")
            {
                SendResponse(stream, 405, "Method Not Allowed");
                return null;
            }

            string target = parts[1];
            int queryStart = target.IndexOf('?');
            string path = queryStart < 0 ? target : target.Substring(0, queryStart);
            if (path != session.RedirectPath)
            {
                SendResponse(stream, 404, "Not Found");
                return null;
            }
            if (queryStart < 0 || !MatchesHost(request, lineEnd, session.RedirectHost + ":" + session.RedirectPort))
            {
                SendResponse(stream, 400, "Bad Request");
                return null;
            }

            string error = ReadCallback(target.Substring(queryStart + 1), session, out code);
            if (code == null && !IsTerminalCallback(error))
            {
                SendResponse(stream, 400, "Invalid Callback");
                return null;
            }
            try { SendResponse(stream, 200, StaticPage(code != null ? "success" : "access_denied")); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            return error;
        }

        static bool MatchesHost(string request, int lineEnd, string expectedHost)
        {
            bool matched = false;
            int start = lineEnd + 2;
            while ((lineEnd = request.IndexOf("\r\n", start, StringComparison.Ordinal)) > start)
            {
                string header = request.Substring(start, lineEnd - start);
                if (header.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
                {
                    if (matched || header.Substring(5).Trim(' ', '\t') != expectedHost) return false;
                    matched = true;
                }
                start = lineEnd + 2;
            }
            return matched;
        }

        static string ReadRequest(NetworkStream stream)
        {
            var buffer = new byte[MaxRequestBytes];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
                string request = Encoding.ASCII.GetString(buffer, 0, total);
                int end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0) return request.Substring(0, end + 4);
            }
            return null;
        }

        static string ReadCallback(string queryString, SignInSession session, out string code)
        {
            code = null;
            foreach (char value in queryString)
                if (value <= ' ' || value >= 127 || value == '#') return "invalid callback query";
            var query = ParseQuery(queryString);
            if (query == null) return "duplicate callback parameters";
            string state;
            if (!query.TryGetValue("state", out state) || !ConstantTimeEquals(state, session.State))
                return "state mismatch";
            string error;
            if (query.TryGetValue("error", out error))
                return error == "access_denied" ? error : "authorization failed";
            if (!query.TryGetValue("code", out code) || string.IsNullOrEmpty(code))
            {
                code = null;
                return "missing callback code";
            }
            return null;
        }

        static bool IsTerminalCallback(string error)
        {
            return error == "access_denied" || error == "authorization failed";
        }

        void SendResponse(NetworkStream stream, int code, string body)
        {
            string status = code == 200 ? "OK" : code == 400 ? "Bad Request" : code == 404 ? "Not Found" : code == 405 ? "Method Not Allowed" : "Error";
            string response = "HTTP/1.1 " + code + " " + status + "\r\n"
                + "Content-Type: text/html; charset=utf-8\r\n"
                + "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n"
                + "Connection: close\r\n"
                + "\r\n" + body;
            byte[] data = Encoding.UTF8.GetBytes(response);
            stream.Write(data, 0, data.Length);
        }

        string StaticPage(string result)
        {
            string message = result == "success" ? "Sign-in successful. You can close this tab." : "Sign-in was denied.";
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body><p>" + message + "</p></body></html>";
        }

        GeminiOAuthResult ExchangeAndUserInfo(string code, SignInSession session, CancellationToken token)
        {
            string refreshToken = null;
            string accessToken = null;
            DateTime expiry = DateTime.MinValue;
            string workingSecret = null;

            for (int i = 0; i < secretCandidates.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string secret = secretCandidates[i];
                var result = TryExchange(code, session, secret, token);
                if (result.Error == null)
                {
                    if (Array.IndexOf((result.Scope ?? "").Split(' '), RequiredScope) < 0)
                        return new GeminiOAuthResult
                        {
                            Error = L.T("Silakan login ulang dan izinkan akses cloud-platform.",
                                "Please sign in again and grant cloud-platform access.")
                        };
                    refreshToken = result.RefreshToken;
                    accessToken = result.AccessToken;
                    expiry = result.Expiry;
                    workingSecret = secret;
                    break;
                }
                if (result.Error != "invalid_client")
                    return new GeminiOAuthResult { Error = result.Error };
            }

            if (accessToken == null)
                return new GeminiOAuthResult { Error = "invalid_client" };

            string email = FetchEmail(accessToken, token);
            if (email == null)
                return new GeminiOAuthResult { Error = "userinfo failed" };

            if (string.IsNullOrEmpty(refreshToken))
                return new GeminiOAuthResult { Error = "missing refresh token" };

            var r = new GeminiOAuthResult();
            r.RefreshToken = refreshToken;
            r.AccessToken = accessToken;
            r.Expiry = expiry;
            r.ClientSecret = workingSecret;
            r.Email = email;
            return r;
        }

        struct ExchangeResult
        {
            public string RefreshToken;
            public string AccessToken;
            public DateTime Expiry;
            public string Scope;
            public string Error;
        }

        ExchangeResult TryExchange(string code, SignInSession session, string secret, CancellationToken token)
        {
            var body = "code=" + Uri.EscapeDataString(code)
                + "&client_id=" + Uri.EscapeDataString(ClientId)
                + "&client_secret=" + Uri.EscapeDataString(secret)
                + "&redirect_uri=" + Uri.EscapeDataString(session.RedirectUri)
                + "&grant_type=authorization_code"
                + "&code_verifier=" + Uri.EscapeDataString(session.Verifier);
            try
            {
                string response = PostForm(tokenUrl, body, token);
                object root = Json.Parse(response);
                string error = Json.Str(root, "error");
                if (error != null)
                {
                    if (error == "invalid_client") return new ExchangeResult { Error = "invalid_client" };
                    return new ExchangeResult { Error = "token exchange failed" };
                }
                string access = Json.Str(root, "access_token");
                string refresh = Json.Str(root, "refresh_token");
                double? expiresIn = Json.Num(root, "expires_in");
                DateTime exp = expiresIn.HasValue ? DateTime.Now.AddSeconds(expiresIn.Value) : DateTime.Now.AddMinutes(60);
                return new ExchangeResult { AccessToken = access, RefreshToken = refresh, Expiry = exp, Scope = Json.Str(root, "scope") };
            }
            catch (HttpException ex)
            {
                if ((ex.Code == 400 || ex.Code == 401) && ex.Message == "invalid_client")
                    return new ExchangeResult { Error = "invalid_client" };
                return new ExchangeResult { Error = "token exchange failed (" + ex.Code + ")" };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                return new ExchangeResult { Error = "token exchange network error" };
            }
        }

        string FetchEmail(string accessToken, CancellationToken token)
        {
            try
            {
                var request = CreateRequest(userInfoUrl);
                request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken;
                string response = Send(request, null, token);
                string email = Json.Str(Json.Parse(response), "email");
                return string.IsNullOrEmpty(email) ? null : email;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        public GeminiRefreshResult Refresh(GeminiTokenStore store, CancellationToken stopping)
        {
            if (string.IsNullOrEmpty(store.RefreshToken) || string.IsNullOrEmpty(store.ClientSecret))
                return new GeminiRefreshResult { Error = "missing credentials" };
            string body = "client_id=" + Uri.EscapeDataString(ClientId)
                + "&client_secret=" + Uri.EscapeDataString(store.ClientSecret)
                + "&refresh_token=" + Uri.EscapeDataString(store.RefreshToken)
                + "&grant_type=refresh_token";
            try
            {
                string response = PostForm(tokenUrl, body, stopping);
                object root = Json.Parse(response);
                string error = Json.Str(root, "error");
                if (error != null)
                {
                    if (error == "invalid_grant")
                        return new GeminiRefreshResult { SignInAgain = true, Error = L.T("Silakan login ulang.", "Please sign in again.") };
                    return new GeminiRefreshResult { Error = "refresh failed" };
                }
                string access = Json.Str(root, "access_token");
                if (string.IsNullOrEmpty(access))
                    return new GeminiRefreshResult { Error = "refresh returned no access token" };
                double? expiresIn = Json.Num(root, "expires_in");
                DateTime expiry = expiresIn.HasValue ? DateTime.Now.AddSeconds(expiresIn.Value) : DateTime.Now.AddMinutes(60);
                string newRefresh = Json.Str(root, "refresh_token");
                store.AccessToken = access;
                store.Expiry = expiry;
                if (!string.IsNullOrEmpty(newRefresh) && newRefresh != store.RefreshToken)
                    store.RefreshToken = newRefresh;
                return new GeminiRefreshResult { Success = true };
            }
            catch (HttpException ex)
            {
                if (ex.Code == 400 && ex.Message == "invalid_grant")
                    return new GeminiRefreshResult { SignInAgain = true, Error = L.T("Silakan login ulang.", "Please sign in again.") };
                return new GeminiRefreshResult { Error = "refresh network error (" + ex.Code + ")" };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                return new GeminiRefreshResult { Error = "refresh network error" };
            }
        }

        public void Revoke(string refreshToken, CancellationToken stopping)
        {
            if (string.IsNullOrEmpty(refreshToken)) return;
            try
            {
                string body = "token=" + Uri.EscapeDataString(refreshToken);
                var revokeCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                revokeCts.CancelAfter(5000);
                using (revokeCts) PostForm(revokeUrl, body, revokeCts.Token);
            }
            catch { }
        }

        static string PostForm(string url, string body, CancellationToken token)
        {
            var request = CreateRequest(url);
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            return Send(request, body, token, true);
        }

        internal static string PostQuota(string url, string accessToken, string json, CancellationToken token)
        {
            var request = CreateRequest(url);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.UserAgent = "antigravity";
            request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken;
            return Send(request, json, token);
        }

        const int HttpTimeoutMs = 20000;
        const int MaxResponseBytes = 1024 * 1024;

        static HttpWebRequest CreateRequest(string url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Timeout = HttpTimeoutMs;
            request.ReadWriteTimeout = HttpTimeoutMs;
            request.AllowAutoRedirect = false;
            request.Accept = "application/json";
            request.UserAgent = AppInfo.UserAgent;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            return request;
        }

        static string Send(HttpWebRequest request, string body, CancellationToken token, bool readOAuthError = false)
        {
            token.ThrowIfCancellationRequested();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (deadline.Token.Register(request.Abort))
            {
                deadline.CancelAfter(HttpTimeoutMs);
                try
                {
                    return SendRequest(request, body, readOAuthError);
                }
                catch (Exception)
                {
                    token.ThrowIfCancellationRequested();
                    if (deadline.IsCancellationRequested) throw new TimeoutException("gemini request timed out");
                    throw;
                }
            }
        }

        static string SendRequest(HttpWebRequest request, string body, bool readOAuthError)
        {
            try
            {
                if (body != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    request.ContentLength = bytes.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode >= 300) throw new HttpException((int)response.StatusCode, "HTTP request failed");
                    return ReadResponse(response);
                }
            }
            catch (WebException ex)
            {
                using (var response = ex.Response as HttpWebResponse)
                {
                    if (response == null) throw;
                    string message = readOAuthError ? OAuthError(ReadResponse(response)) : "HTTP request failed";
                    throw new HttpException((int)response.StatusCode, message);
                }
            }
        }

        static string ReadResponse(HttpWebResponse response)
        {
            if (response.ContentLength > MaxResponseBytes) throw new IOException("gemini response too large");
            using (var stream = response.GetResponseStream())
            using (var body = new MemoryStream())
            {
                var buffer = new byte[8192];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (body.Length + read > MaxResponseBytes) throw new IOException("gemini response too large");
                    body.Write(buffer, 0, read);
                }
                return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
            }
        }

        static string OAuthError(string body)
        {
            string error;
            try { error = Json.Str(Json.Parse(body), "error"); }
            catch (ArgumentException) { return "OAuth request failed"; }
            catch (InvalidOperationException) { return "OAuth request failed"; }
            return error == "invalid_client" || error == "invalid_grant" ? error : "OAuth request failed";
        }

        static string RandomState()
        {
            var bytes = new byte[32];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            return Base64UrlEncode(bytes);
        }

        static string CodeChallengeS256(string verifier)
        {
            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(Encoding.ASCII.GetBytes(verifier));
            return Base64UrlEncode(hash);
        }

        static string Base64UrlEncode(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static void AppendParam(StringBuilder sb, string key, string value)
        {
            if (sb.Length > 0) sb.Append('&');
            sb.Append(Uri.EscapeDataString(key));
            sb.Append('=');
            sb.Append(Uri.EscapeDataString(value));
        }

        static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (query.StartsWith("?", StringComparison.Ordinal)) query = query.Substring(1);
            foreach (string part in query.Split('&'))
            {
                if (string.IsNullOrEmpty(part)) continue;
                int eq = part.IndexOf('=');
                if (eq < 0) continue;
                string key = Uri.UnescapeDataString(part.Substring(0, eq));
                string val = Uri.UnescapeDataString(part.Substring(eq + 1));
                if (result.ContainsKey(key)) return null;
                result.Add(key, val);
            }
            return result;
        }
    }
}
