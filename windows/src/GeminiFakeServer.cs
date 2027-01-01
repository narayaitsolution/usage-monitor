using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace UsageMonitor
{
    sealed class GeminiFakeServer : IDisposable
    {
        readonly TcpListener tokenListener;
        readonly TcpListener userInfoListener;
        readonly TcpListener quotaListener;
        readonly Thread tokenThread, userInfoThread, quotaThread;
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        int callbackPort;

        public string TokenUrl { get { return "http://127.0.0.1:" + ((IPEndPoint)tokenListener.LocalEndpoint).Port + "/token"; } }
        public string UserInfoUrl { get { return "http://127.0.0.1:" + ((IPEndPoint)userInfoListener.LocalEndpoint).Port + "/userinfo"; } }
        public string CloudCodeUrl { get { return "http://127.0.0.1:" + ((IPEndPoint)quotaListener.LocalEndpoint).Port + "/v1internal:"; } }
        public string RevokeUrl { get { return "http://127.0.0.1:" + ((IPEndPoint)tokenListener.LocalEndpoint).Port + "/revoke"; } }
        public int CallbackPort { get { return callbackPort; } set { callbackPort = value; } }

        public string TokenResponse = "{\"access_token\":\"atok\",\"refresh_token\":\"rtok\",\"expires_in\":3600}";
        public string UserInfoResponse = "{\"email\":\"user@example.com\",\"scope\":\"https://www.googleapis.com/auth/cloud-platform\"}";
        public string QuotaResponse = "{\"groups\":[]}";
        public string LoadCodeAssistResponse = "{\"cloudaicompanionProject\":\"fake-project\",\"paidTier\":{\"name\":\"Starter\"}}";
        public int QuotaStatus = 200;
        public bool TokenErrorFirst;

        public GeminiFakeServer()
        {
            tokenListener = new TcpListener(IPAddress.Loopback, 0);
            userInfoListener = new TcpListener(IPAddress.Loopback, 0);
            quotaListener = new TcpListener(IPAddress.Loopback, 0);
            tokenListener.Start();
            userInfoListener.Start();
            quotaListener.Start();
            tokenThread = new Thread(TokenLoop) { IsBackground = true };
            userInfoThread = new Thread(UserInfoLoop) { IsBackground = true };
            quotaThread = new Thread(QuotaLoop) { IsBackground = true };
            tokenThread.Start();
            userInfoThread.Start();
            quotaThread.Start();
        }

        void TokenLoop()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = tokenListener.AcceptTcpClient(); }
                catch { break; }
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    var buffer = new byte[4096];
                    int read = 0;
                    try { read = stream.Read(buffer, 0, buffer.Length); } catch { continue; }
                    if (read <= 0) continue;
                    string body;
                    if (TokenErrorFirst)
                    {
                        TokenErrorFirst = false;
                        body = "{\"error\":\"invalid_client\"}";
                    }
                    else
                        body = TokenResponse;
                    Respond(stream, 200, "application/json", body);
                }
            }
        }

        void UserInfoLoop()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = userInfoListener.AcceptTcpClient(); }
                catch { break; }
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    var buffer = new byte[4096];
                    try { stream.Read(buffer, 0, buffer.Length); } catch { continue; }
                    Respond(stream, 200, "application/json", UserInfoResponse);
                }
            }
        }

        void QuotaLoop()
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = quotaListener.AcceptTcpClient(); }
                catch { break; }
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    var buffer = new byte[8192];
                    int read;
                    try { read = stream.Read(buffer, 0, buffer.Length); } catch { continue; }
                    if (read <= 0) continue;
                    string request = Encoding.ASCII.GetString(buffer, 0, read);
                    if (QuotaStatus != 200)
                    {
                        Respond(stream, QuotaStatus, "application/json", "{\"error\":\"blocked\"}");
                        continue;
                    }
                    if (request.Contains("loadCodeAssist"))
                        Respond(stream, 200, "application/json", LoadCodeAssistResponse);
                    else
                        Respond(stream, 200, "application/json", QuotaResponse);
                }
            }
        }

        static void Respond(NetworkStream stream, int code, string contentType, string body)
        {
            string status = code == 200 ? "OK" : "Error";
            string response = "HTTP/1.1 " + code + " " + status + "\r\n"
                + "Content-Type: " + contentType + "\r\n"
                + "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n"
                + "Connection: close\r\n"
                + "\r\n" + body;
            byte[] data = Encoding.UTF8.GetBytes(response);
            try { stream.Write(data, 0, data.Length); } catch { }
        }

        public void Dispose()
        {
            cts.Cancel();
            try { tokenListener.Stop(); } catch { }
            try { userInfoListener.Stop(); } catch { }
            try { quotaListener.Stop(); } catch { }
        }
    }
}
