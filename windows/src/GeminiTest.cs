using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsageMonitor
{
    static class GeminiTest
    {
        sealed class TestServer : IDisposable
        {
            readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            readonly CancellationTokenSource stopping = new CancellationTokenSource();
            readonly Task server;
            readonly string address;

            public string TokenUrl { get { return address + "/token"; } }
            public string UserInfoUrl { get { return address + "/userinfo"; } }
            public string RevokeUrl { get { return address + "/revoke"; } }
            public string CloudCodeUrl { get { return address + "/v1internal:"; } }
            public volatile string TokenResponse;
            public volatile string UserInfoResponse;
            public volatile string QuotaResponse = "{\"groups\":[]}";
            public readonly string LoadCodeAssistResponse = "{\"cloudaicompanionProject\":\"fake-project\",\"paidTier\":{\"name\":\"Starter\"}}";
            public volatile int QuotaStatus = 200;
            public volatile bool TokenErrorFirst;

            public TestServer()
            {
                listener.Start();
                address = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                server = Task.Run((Action)Serve);
            }

            void Serve()
            {
                while (!stopping.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = listener.AcceptTcpClient(); }
                    catch (SocketException) { if (stopping.IsCancellationRequested) return; throw; }
                    catch (InvalidOperationException) { if (stopping.IsCancellationRequested) return; throw; }
                    using (client)
                    using (stopping.Token.Register(client.Close))
                    {
                        try { ServeRequest(client.GetStream()); }
                        catch (IOException) { }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { if (!stopping.IsCancellationRequested) throw; }
                    }
                }
            }

            void ServeRequest(NetworkStream stream)
            {
                string request = ReadHttpRequest(stream);
                if (request.StartsWith("POST /token ", StringComparison.Ordinal))
                {
                    if (TokenErrorFirst)
                    {
                        TokenErrorFirst = false;
                        WriteHttpResponse(stream, "{\"error\":\"invalid_client\"}", 401);
                    }
                    else WriteHttpResponse(stream, TokenResponse);
                }
                else if (request.StartsWith("GET /userinfo ", StringComparison.Ordinal))
                    WriteHttpResponse(stream, UserInfoResponse);
                else if (QuotaStatus != 200)
                    WriteHttpResponse(stream, "{\"error\":\"blocked\"}", QuotaStatus);
                else if (request.StartsWith("POST /v1internal:loadCodeAssist ", StringComparison.Ordinal))
                    WriteHttpResponse(stream, LoadCodeAssistResponse);
                else
                    WriteHttpResponse(stream, QuotaResponse);
            }

            public void Dispose()
            {
                stopping.Cancel();
                listener.Stop();
                try { server.GetAwaiter().GetResult(); }
                finally { stopping.Dispose(); }
            }
        }

        public static void Run(string outputPath)
        {
            var sb = new StringBuilder();
            string testRoot = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            try
            {
                using (var fake = new TestServer())
                {
                    TestSignInLoopback(sb, fake);
                    TestSignInPaste(sb, fake);
                    TestWrongState(sb, fake);
                    TestWrongPath(sb, fake);
                    TestWrongPort(sb, fake);
                    TestWrongMethod(sb, fake);
                    TestAccessDenied(sb, fake);
                    TestInvalidClientThenSuccess(sb, fake);
                    TestRefresh(sb, fake);
                    TestRotatedToken(sb, fake);
                    TestInvalidGrant(sb, fake);
                    TestUsage(sb, fake, testRoot);
                    TestHttpLimits(sb, fake);
                    TestListenerClosesBeforeExchange(sb, fake);
                    TestEncryptedFile(sb, testRoot);
                    TestCancel(sb, fake);
                }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("FATAL: " + ex.GetType().Name + ": " + ex.Message);
            }
            File.WriteAllText(outputPath, sb.ToString());
        }

        static string SignInTokenResponse(string scope)
        {
            return "{\"access_token\":\"atok\",\"refresh_token\":\"rtok\",\"expires_in\":3600"
                + (scope == null ? "" : ",\"scope\":\"" + scope + "\"") + "}";
        }

        static void Check(StringBuilder report, string name, bool passed)
        {
            report.AppendLine(name + ": " + (passed ? "PASS" : "FAIL"));
            if (!passed) Environment.ExitCode = 1;
        }

        static GeminiOAuth MakeOAuth(TestServer fake, CancellationToken stopping, int secretCount)
        {
            return new GeminiOAuth(MakeFakeSecrets(secretCount), stopping,
                fake.TokenUrl, fake.UserInfoUrl, fake.RevokeUrl);
        }

        sealed class SignInHolder
        {
            public GeminiOAuth.SignInSession Session;
            public Task<GeminiOAuthResult> Completion;
            public int Port { get { return Session.RedirectPort; } }
            public string AuthUrl { get { return Session.AuthUrl; } }
            public GeminiOAuthResult Result { get { return Completion.Status == TaskStatus.RanToCompletion ? Completion.Result : null; } }
        }

        static SignInHolder StartSignIn(GeminiOAuth oauth, CancellationToken cts)
        {
            var holder = new SignInHolder { Session = oauth.PrepareSignIn() };
            holder.Completion = Task.Run(() => AcceptAndWait(oauth, holder.Session, cts));
            return holder;
        }

        static GeminiOAuthResult AcceptAndWait(GeminiOAuth oauth, GeminiOAuth.SignInSession session, CancellationToken token)
        {
            try
            {
                return oauth.AcceptCallback(session, token);
            }
            finally
            {
                GeminiOAuth.CloseSession(session);
            }
        }

        static void TestSignInLoopback(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var holder = StartSignIn(oauth, cts.Token);
                fake.TokenResponse = SignInTokenResponse("email " + GeminiOAuth.RequiredScope + " profile");
                fake.UserInfoResponse = "{\"email\":\"user@example.com\"}";
                string state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                SendCallback(holder, "code=fake_code&state=" + state);
                WaitForCompletion(holder, 10000);
                var result = holder.Result;
                Check(sb, "scope_from_token", result != null && result.Error == null
                    && result.Email == "user@example.com" && result.RefreshToken == "rtok");
                foreach (string scope in new[] { null, GeminiOAuth.RequiredScope + ".extra" })
                {
                    fake.TokenResponse = SignInTokenResponse(scope);
                    var session = oauth.PrepareSignIn();
                    try
                    {
                        var rejected = oauth.CompleteFromPaste(session,
                            session.RedirectUri + "?code=x&state=" + session.State);
                        Check(sb, scope == null ? "missing_scope" : "scope_substring",
                            rejected.Error != null && rejected.Error.IndexOf("sign in again", StringComparison.OrdinalIgnoreCase) >= 0);
                    }
                    finally { GeminiOAuth.CloseSession(session); }
                }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("sign_in_loopback: exception=" + ex.GetType().Name + " " + ex.Message);
            }
        }

        static void TestSignInPaste(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var session = oauth.PrepareSignIn();
                fake.TokenResponse = SignInTokenResponse(GeminiOAuth.RequiredScope);
                fake.UserInfoResponse = "{\"email\":\"paste@example.com\"}";
                try
                {
                    string query = "?code=paste_code&state=" + session.State;
                    string pastedUrl = session.RedirectUri + query;
                    string alternate = session.RedirectHost == "localhost" ? "127.0.0.1" : "localhost";
                    Check(sb, "pasted_redirect_validation",
                        oauth.CompleteFromPaste(session, session.RedirectUri.Replace(session.RedirectHost, alternate) + query).Error != null
                        && oauth.CompleteFromPaste(session, pastedUrl + "#fragment").Error != null
                        && oauth.CompleteFromPaste(session, pastedUrl.Replace("http://", "http://user@")).Error != null
                        && oauth.CompleteFromPaste(session, pastedUrl + new string('x', 8192)).Error != null
                        && oauth.CompleteFromPaste(session, session.RedirectUri + "?error=access_denied&state=wrong").Error == "state mismatch");
                    var pasteResult = oauth.CompleteFromPaste(session, pastedUrl);
                    Check(sb, "sign_in_paste", pasteResult.Error == null && pasteResult.Email == "paste@example.com");
                    if (pasteResult.Error != null) sb.AppendLine("sign_in_paste error: " + pasteResult.Error);
                }
                finally { GeminiOAuth.CloseSession(session); }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("sign_in_paste: exception=" + ex.GetType().Name + " " + ex.Message);
            }
        }

        static void TestWrongState(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(10000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var holder = StartSignIn(oauth, cts.Token);
                Check(sb, "wrong_state", SendCallback(holder, "code=fake_code&state=wrong_state").StartsWith("HTTP/1.1 400")
                    && !holder.Completion.IsCompleted);
                cts.Cancel();
                WaitForCompletion(holder, 3000);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("wrong_state: exception=" + ex.GetType().Name);
            }
        }

        static void TestWrongPath(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(10000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var holder = StartSignIn(oauth, cts.Token);
                string state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                string headers = " HTTP/1.1\r\nHost: " + holder.Session.RedirectHost + ":" + holder.Port;
                string fromHeader = SendRawRequest(holder.Port, IPAddress.Loopback, "GET /oauth-callback" + headers
                    + "\r\nX-Callback: ?code=fake_code&state=" + state + "\r\n\r\n");
                Check(sb, "query_only_from_request_target", fromHeader.StartsWith("HTTP/1.1 400"));
                for (int index = 0; index < 6; index++)
                    SendCallback(holder, "code=fake_code&state=" + state, "/wrong-path");
                SendCallback(holder, "code=fake_code&state=" + state, "/oauth-callback", holder.Session.RedirectHost == "localhost");
                WaitForCompletion(holder, 5000);
                Check(sb, "reject_then_correct_callback", holder.Result != null && holder.Result.Email != null);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("wrong_path: exception=" + ex.GetType().Name);
            }
        }

        static void TestWrongPort(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(10000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var session = oauth.PrepareSignIn();
                try
                {
                    int wrongPort = session.RedirectPort == 9999 ? 9998 : 9999;
                    var pasteResult = oauth.CompleteFromPaste(session,
                        "http://" + session.RedirectHost + ":" + wrongPort + "/oauth-callback?code=x&state=" + session.State);
                    Check(sb, "wrong_port", pasteResult.Error == "callback address mismatch");
                }
                finally { GeminiOAuth.CloseSession(session); }
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("wrong_port: exception=" + ex.GetType().Name);
            }
        }

        static void TestWrongMethod(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(10000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var holder = StartSignIn(oauth, cts.Token);
                string state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                string response = SendRawRequest(holder.Port, IPAddress.Loopback, "POST /oauth-callback?code=fake_code&state="
                    + state + " HTTP/1.1\r\nHost: " + holder.Session.RedirectHost + ":" + holder.Port + "\r\n\r\n");
                Check(sb, "wrong_method", response.StartsWith("HTTP/1.1 405") && !holder.Completion.IsCompleted);
                cts.Cancel();
                WaitForCompletion(holder, 3000);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("wrong_method: exception=" + ex.GetType().Name);
            }
        }

        static void TestAccessDenied(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(10000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var holder = StartSignIn(oauth, cts.Token);
                string state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                SendCallback(holder, "error=access_denied");
                SendCallback(holder, "error=access_denied&state=wrong_state");
                bool stillWaiting = !holder.Completion.IsCompleted;
                SendCallback(holder, "code=fake_code&state=" + state);
                WaitForCompletion(holder, 5000);
                Check(sb, "access_denied_wrong_state_ignored", stillWaiting && holder.Result != null && holder.Result.Email != null);

                holder = StartSignIn(oauth, cts.Token);
                state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                SendCallback(holder, "error=access_denied&state=" + state);
                WaitForCompletion(holder, 5000);
                var result = holder.Result;
                Check(sb, "access_denied_matching_state", result != null && result.Error == "access_denied");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("access_denied: exception=" + ex.GetType().Name);
            }
        }

        static void TestInvalidClientThenSuccess(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                fake.TokenErrorFirst = true;
                var oauth = MakeOAuth(fake, cts.Token, 2);
                var holder = StartSignIn(oauth, cts.Token);
                fake.TokenResponse = SignInTokenResponse(GeminiOAuth.RequiredScope);
                fake.UserInfoResponse = "{\"email\":\"multi@example.com\",\"scope\":\"https://www.googleapis.com/auth/cloud-platform\"}";
                string state = ExtractParam(new Uri(holder.AuthUrl).Query, "state");
                SendCallback(holder, "code=fake_code&state=" + state);
                WaitForCompletion(holder, 10000);
                var result = holder.Result;
                Check(sb, "invalid_client_then_success", result != null && result.Error == null
                    && result.Email == "multi@example.com" && result.ClientSecret == MakeFakeSecrets(2)[1]);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("invalid_client_then_success: exception=" + ex.GetType().Name + " " + ex.Message);
            }
            finally { fake.TokenErrorFirst = false; }
        }

        static void TestRefresh(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var store = new GeminiTokenStore();
                store.RefreshToken = "fake_refresh";
                store.ClientSecret = MakeFakeSecrets(1)[0];
                store.AccessToken = "old_token";
                store.Expiry = DateTime.Now.AddMinutes(-5);
                fake.TokenResponse = "{\"access_token\":\"new_token\",\"expires_in\":3600}";
                var result = oauth.Refresh(store, cts.Token);
                Check(sb, "refresh", result.Success && store.AccessToken == "new_token");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("refresh: exception=" + ex.GetType().Name + " " + ex.Message);
            }
        }

        static void TestRotatedToken(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var store = new GeminiTokenStore();
                store.RefreshToken = "old_refresh";
                store.ClientSecret = MakeFakeSecrets(1)[0];
                store.AccessToken = "old_token";
                store.Expiry = DateTime.Now.AddMinutes(-5);
                fake.TokenResponse = "{\"access_token\":\"new_token2\",\"refresh_token\":\"rotated_refresh\",\"expires_in\":3600}";
                var result = oauth.Refresh(store, cts.Token);
                Check(sb, "rotated_token", result.Success && store.RefreshToken == "rotated_refresh");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("rotated_token: exception=" + ex.GetType().Name);
            }
        }

        static void TestInvalidGrant(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(30000);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                var store = new GeminiTokenStore();
                store.RefreshToken = "invalid_refresh";
                store.ClientSecret = MakeFakeSecrets(1)[0];
                fake.TokenResponse = "{\"error\":\"invalid_grant\"}";
                var result = oauth.Refresh(store, cts.Token);
                Check(sb, "invalid_grant", result.SignInAgain && !result.Success);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("invalid_grant: exception=" + ex.GetType().Name);
            }
        }

        static void TestUsage(StringBuilder sb, TestServer fake, string testRoot)
        {
            string folder = Path.Combine(testRoot, "gemini-usage-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var store = new GeminiTokenStore
                {
                    RefreshToken = "old_refresh", ClientSecret = "stored_secret", AccessToken = "old_access",
                    Expiry = DateTime.Now.AddMinutes(-5), Email = "usage@example.com"
                };
                store.Save(folder);
                fake.TokenResponse = "{\"access_token\":\"new_access\",\"refresh_token\":\"new_refresh\",\"expires_in\":3600}";
                using (var tokenFile = File.Open(GeminiTokenStore.PathFor(folder), FileMode.Open, FileAccess.Read, FileShare.Read))
                    TestRotatedFetch(sb, fake, folder, store.Email);

                var oauth = new GeminiOAuth(null, CancellationToken.None, fake.TokenUrl, fake.UserInfoUrl, fake.RevokeUrl);
                foreach (int code in new[] { 403, 429 })
                {
                    fake.QuotaStatus = code;
                    var fresh = new UsageDispatch.GeminiUsage(oauth, fake.CloudCodeUrl, null);
                    var result = fresh.Fetch(folder, CancellationToken.None);
                    Check(sb, "quota_" + code, result.Error != null && result.Error.Contains("(" + code + ")")
                        && result.RateLimited == (code == 429));
                }
            }
            finally
            {
                fake.QuotaStatus = 200;
                Directory.Delete(folder, true);
            }
        }

        static void TestRotatedFetch(StringBuilder sb, TestServer fake, string folder, string email)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using (var deadline = new CancellationTokenSource(10000))
                {
                    string url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                    var oauth = new GeminiOAuth(null, deadline.Token, url + "/token", fake.UserInfoUrl, fake.RevokeUrl);
                    var usage = new UsageDispatch.GeminiUsage(oauth, url + "/v1internal:", null);
                    var fetch = Task.Run(() => usage.Fetch(folder, deadline.Token));
                    string tokenRequest = Reply(listener, fake.TokenResponse);
                    string loadRequest = Reply(listener, fake.LoadCodeAssistResponse);
                    string quotaRequest = Reply(listener,
                        "{\"groups\":[{\"displayName\":\"Gemini\",\"buckets\":[{\"window\":\"weekly\",\"remainingFraction\":0.5}]}]}");
                    var result = fetch.GetAwaiter().GetResult();
                    Check(sb, "agy_removed_fetch_via_stored_secret", result.Error == null && result.Plan == "Starter"
                        && result.Account == email && tokenRequest.Contains("&client_secret=stored_secret&"));
                    Check(sb, "save_failure_keeps_rotation", usage.RefreshToken == "new_refresh"
                        && loadRequest.Contains("Authorization: Bearer new_access") && quotaRequest.Contains("Authorization: Bearer new_access")
                        && GeminiTokenStore.Load(folder).RefreshToken == "old_refresh" && Directory.GetFiles(folder).Length == 1);
                    Check(sb, "throttling", usage.Fetch(folder, deadline.Token) == result);
                }
            }
            finally { listener.Stop(); }
        }

        static string Reply(TcpListener listener, string body)
        {
            var connection = listener.AcceptTcpClientAsync();
            if (!connection.Wait(3000)) throw new TimeoutException("fake HTTP request did not connect");
            using (var client = connection.Result)
            using (var stream = client.GetStream())
            {
                string request = ReadHttpRequest(stream);
                WriteHttpResponse(stream, body);
                return request;
            }
        }

        static string ReadHttpRequest(NetworkStream stream)
        {
            stream.ReadTimeout = 3000;
            stream.WriteTimeout = 3000;
            using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
            {
                var request = new StringBuilder();
                int contentLength = 0;
                string header;
                while (!string.IsNullOrEmpty(header = reader.ReadLine()))
                {
                    request.AppendLine(header);
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        contentLength = int.Parse(header.Substring("Content-Length:".Length).Trim());
                    if (header.Equals("Expect: 100-continue", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                        stream.Write(response, 0, response.Length);
                    }
                }
                var content = new char[contentLength];
                if (reader.ReadBlock(content, 0, content.Length) != content.Length)
                    throw new IOException("fake HTTP request had an incomplete body");
                return request.Append(content).ToString();
            }
        }

        static void WriteHttpResponse(NetworkStream stream, string body, int status = 200)
        {
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + (status == 200 ? " OK" : " Error")
                + "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n" + body);
            stream.Write(response, 0, response.Length);
        }

        static void TestHttpLimits(StringBuilder sb, TestServer fake)
        {
            fake.QuotaResponse = new string('x', 1024 * 1024 + 1);
            try
            {
                GeminiOAuth.PostQuota(fake.CloudCodeUrl + "retrieveUserQuotaSummary", "fake", "{}", CancellationToken.None);
                Check(sb, "http_response_cap", false);
            }
            catch (IOException error) { Check(sb, "http_response_cap", error.Message == "gemini response too large"); }
            finally { fake.QuotaResponse = "{\"groups\":[]}"; }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using (var cancellation = new CancellationTokenSource())
                {
                    string url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                    var request = Task.Run(() =>
                    {
                        try { GeminiOAuth.PostQuota(url, "fake", "{}", cancellation.Token); }
                        catch (OperationCanceledException) { return true; }
                        return false;
                    });
                    var connection = listener.AcceptTcpClientAsync();
                    bool connected = connection.Wait(3000);
                    var elapsed = Stopwatch.StartNew();
                    cancellation.Cancel();
                    bool cancelled = request.Wait(3000) && request.Result;
                    if (connected) connection.Result.Close();
                    Check(sb, "http_abort_stalled_request", connected && cancelled && elapsed.ElapsedMilliseconds < 3000);
                }
                TestAbsoluteHttpDeadline(sb, listener);
            }
            finally { listener.Stop(); }
        }

        static void TestAbsoluteHttpDeadline(StringBuilder sb, TcpListener listener)
        {
            using (var safety = new CancellationTokenSource(25000))
            {
                string url = "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                var request = Task.Run(() =>
                {
                    try { GeminiOAuth.PostQuota(url, "fake", "{}", safety.Token); }
                    catch (TimeoutException) { return true; }
                    return false;
                });
                var connection = listener.AcceptTcpClientAsync();
                if (!connection.Wait(3000)) throw new TimeoutException("deadline test did not connect");
                using (var client = connection.Result)
                using (var stream = client.GetStream())
                {
                    ReadHttpRequest(stream);
                    byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 5000\r\nConnection: close\r\n\r\n");
                    stream.Write(header, 0, header.Length);
                    while (!request.Wait(500))
                    {
                        try { stream.WriteByte((byte)'x'); }
                        catch (IOException) { break; }
                    }
                    Check(sb, "http_absolute_deadline", request.Wait(2000) && request.Result && !safety.IsCancellationRequested);
                }
            }
        }

        static void TestListenerClosesBeforeExchange(StringBuilder sb, TestServer fake)
        {
            var stalledToken = new TcpListener(IPAddress.Loopback, 0);
            stalledToken.Start();
            try
            {
                using (var cancellation = new CancellationTokenSource(10000))
                {
                    string url = "http://127.0.0.1:" + ((IPEndPoint)stalledToken.LocalEndpoint).Port;
                    var oauth = new GeminiOAuth(MakeFakeSecrets(1), cancellation.Token, url, fake.UserInfoUrl, fake.RevokeUrl);
                    var holder = StartSignIn(oauth, cancellation.Token);
                    var connection = stalledToken.AcceptTcpClientAsync();
                    SendCallback(holder, "code=fake_code&state=" + holder.Session.State);
                    if (!connection.Wait(3000)) throw new TimeoutException("token exchange did not connect");
                    using (connection.Result)
                    {
                        bool closed = ListenerClosed(holder.Port, IPAddress.Loopback)
                            && (holder.Session.RedirectHost != "localhost" || ListenerClosed(holder.Port, IPAddress.IPv6Loopback));
                        cancellation.Cancel();
                        var completed = Task.WhenAny(holder.Completion, Task.Delay(3000)).GetAwaiter().GetResult();
                        Check(sb, "listener_closed_before_exchange", closed);
                        bool aborted = holder.Completion.IsCanceled || (holder.Completion.IsFaulted
                            && holder.Completion.Exception.GetBaseException() is OperationCanceledException);
                        Check(sb, "cancel_aborts_token_exchange", completed == holder.Completion && aborted);
                    }
                }
            }
            finally { stalledToken.Stop(); }
        }

        static void TestEncryptedFile(StringBuilder sb, string testRoot)
        {
            string folder = Path.Combine(testRoot, "gemini-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(folder);
                var store = new GeminiTokenStore();
                store.RefreshToken = "test_refresh_token";
                store.AccessToken = "test_access_token";
                store.Expiry = DateTime.Now.AddMinutes(30);
                store.ClientSecret = "test_secret";
                store.Email = "test@example.com";
                store.Save(folder);
                string path = GeminiTokenStore.PathFor(folder);
                byte[] fileBytes = File.ReadAllBytes(path);
                string fileContent = Encoding.UTF8.GetString(fileBytes);
                bool hasPlainToken = fileContent.Contains("test_refresh_token") || fileContent.Contains("test_access_token");
                var loaded = GeminiTokenStore.Load(folder);
                Check(sb, "encrypted_file", !hasPlainToken && loaded.RefreshToken == "test_refresh_token"
                    && loaded.ClientSecret == "test_secret" && loaded.Email == "test@example.com");
                store.RefreshToken = "rotated_test_token";
                store.Save(folder);
                Check(sb, "atomic_replace", GeminiTokenStore.Load(folder).RefreshToken == "rotated_test_token"
                    && Directory.GetFiles(folder).Length == 1);
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("encrypted_file: exception=" + ex.GetType().Name + " " + ex.Message);
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch { }
            }
        }

        static void TestCancel(StringBuilder sb, TestServer fake)
        {
            var cts = new CancellationTokenSource();
            cts.CancelAfter(500);
            try
            {
                var oauth = MakeOAuth(fake, cts.Token, 1);
                int port; string authUrl;
                var result = oauth.SignIn(out port, out authUrl);
                Check(sb, "cancel_closes_listener", ListenerClosed(port, IPAddress.Loopback) && result.Error == "cancelled");
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                sb.AppendLine("cancel: exception=" + ex.GetType().Name);
            }
        }

        static bool ListenerClosed(int port, IPAddress address)
        {
            using (var client = new TcpClient(address.AddressFamily))
            {
                try { client.Connect(address, port); }
                catch (SocketException error) { return error.SocketErrorCode == SocketError.ConnectionRefused; }
            }
            return false;
        }

        static void WaitForCompletion(SignInHolder holder, int timeoutMs)
        {
            if (!holder.Completion.Wait(timeoutMs))
                throw new TimeoutException("callback test did not finish");
        }

        static string SendCallback(SignInHolder holder, string query, string path = "/oauth-callback", bool ipv6 = false)
        {
            string request = "GET " + path + "?" + query + " HTTP/1.1\r\nHost: " + holder.Session.RedirectHost + ":" + holder.Port
                + "\r\nConnection: close\r\n\r\n";
            return SendRawRequest(holder.Port, ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, request);
        }

        static string SendRawRequest(int port, IPAddress address, string request)
        {
            using (var client = new TcpClient(address.AddressFamily))
            {
                client.Connect(address, port);
                using (var stream = client.GetStream())
                {
                    byte[] data = Encoding.UTF8.GetBytes(request);
                    stream.Write(data, 0, data.Length);
                    stream.ReadTimeout = 3000;
                    var buffer = new byte[1024];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    return Encoding.ASCII.GetString(buffer, 0, read);
                }
            }
        }

        static string ExtractParam(string query, string key)
        {
            if (query.StartsWith("?", StringComparison.Ordinal)) query = query.Substring(1);
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq < 0) continue;
                if (Uri.UnescapeDataString(part.Substring(0, eq)) == key)
                    return Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return null;
        }

        static List<string> MakeFakeSecrets(int count)
        {
            var secrets = new List<string>();
            for (int i = 0; i < count; i++)
                secrets.Add("GOCSPX-fakesecret" + i.ToString().PadLeft(28, '0'));
            return secrets;
        }
    }
}


