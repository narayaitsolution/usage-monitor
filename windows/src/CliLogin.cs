using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace UsageMonitor
{
    static class CliLogin
    {
        const string ClaudePrompt = "Paste code here if prompted >";
        public const string ClaudeCredentials = ".credentials.json";
        static readonly Regex ansi = new Regex(@"\x1b\[[0-?]*[ -/]*[@-~]");
        static readonly Regex signInAddress = new Regex(@"https://[^\s\x1b]+");

        public static void Run(WebAccount account, string service, string folder, CancellationToken stopping,
            Func<CliCallback, Action<string>, bool> ready)
        {
            bool codex = service == "chatgpt";
            CliProcess.Run(service, folder, codex ? CodexAppServer.Arguments : "auth login --claudeai", stopping, job =>
            {
                if (codex) RunCodex(job, stopping, ready);
                else RunClaude(job, folder, ready);
                return true;
            });
        }

        static void RunCodex(CliJob job, CancellationToken stopping,
            Func<CliCallback, Action<string>, bool> ready)
        {
            CheckPort();
            var server = new CodexAppServer(job);
            object result = server.Call("account/login/start", new { type = "chatgpt" });
            string loginId = Json.Get(result, "loginId") as string;
            if (!object.Equals(Json.Get(result, "type"), "chatgpt") || string.IsNullOrEmpty(loginId) || loginId.Length > 128)
                throw new IOException("invalid cli login response");
            var callback = new CliCallback(Json.Get(result, "authUrl") as string, true);
            if (ready(callback, address => Forward(address, stopping))) server.WaitForLogin(loginId);
            else server.Call("account/login/cancel", new { loginId = loginId });
        }

        static void CheckPort()
        {
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                socket.ExclusiveAddressUse = true;
                try { socket.Bind(new IPEndPoint(IPAddress.Loopback, CliCallback.CodexPort)); }
                catch (SocketException error)
                {
                    if (error.SocketErrorCode == SocketError.AddressAlreadyInUse || error.SocketErrorCode == SocketError.AccessDenied)
                        throw new CliPortBusyException();
                    throw;
                }
            }
        }

        static void Forward(string address, CancellationToken stopping)
        {
            var request = (HttpWebRequest)WebRequest.Create(address);
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.Timeout = 5000;
            request.ReadWriteTimeout = 5000;
            using (stopping.Register(request.Abort))
            using (request.GetResponse()) { }
        }

        static void RunClaude(CliJob job, string folder, Func<CliCallback, Action<string>, bool> ready)
        {
            var callback = ReadClaudeCallback(job.Output);
            if (!ready(callback, job.Input.WriteLine)) return;
            CliProcess.Drain(job.Output);
            int exit = job.Wait();
            if (exit != 0 || !File.Exists(AccountPaths.Child(folder, ClaudeCredentials)))
                throw new IOException("cli sign-in failed");
        }

        static CliCallback ReadClaudeCallback(StreamReader output)
        {
            var text = new StringBuilder();
            while (text.Length < 65536)
            {
                int next = output.Read();
                if (next < 0) break;
                text.Append((char)next);
                int start = text.Length - ClaudePrompt.Length;
                if (next != '>' || start < 0 || text.ToString(start, ClaudePrompt.Length) != ClaudePrompt) continue;
                CliAddressException rejected = null;
                foreach (Match match in signInAddress.Matches(ansi.Replace(text.ToString(), "")))
                {
                    try { return new CliCallback(match.Value, false); }
                    catch (CliAddressException error) { rejected = error; }
                }
                if (rejected != null) throw rejected;
                break;
            }
            throw new IOException("cli sign-in url or prompt missing");
        }
    }
}
