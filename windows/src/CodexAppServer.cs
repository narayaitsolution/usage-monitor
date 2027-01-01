using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace UsageMonitor
{
    sealed class CodexAppServer
    {
        public const string Arguments = "app-server";
        readonly CliJob job;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
        int requestId;

        public CodexAppServer(CliJob job)
        {
            this.job = job;
            Call("initialize", new { clientInfo = new { name = "usage_monitor", title = AppInfo.Name, version = AppInfo.Version } });
            job.Input.WriteLine("{\"method\":\"initialized\"}");
        }

        public object Call(string method, object parameters)
        {
            int id = ++requestId;
            job.Input.WriteLine(json.Serialize(new { id = id, method = method, @params = parameters }));
            for (int count = 0; count < 256; count++)
            {
                object message = Read();
                if (!object.Equals(Json.Get(message, "id"), id) || Json.Get(message, "method") != null) continue;
                object error = Json.Get(message, "error");
                if (error != null)
                {
                    string description = Json.Get(error, "message") as string;
                    if (method == "account/login/start" && description != null
                        && (description.IndexOf("10048", StringComparison.Ordinal) >= 0
                            || description.IndexOf("address already in use", StringComparison.OrdinalIgnoreCase) >= 0))
                        throw new CliPortBusyException();
                    throw new IOException("cli rpc failed");
                }
                return Json.Get(message, "result");
            }
            throw new IOException("cli rpc response missing");
        }

        public void WaitForLogin(string loginId)
        {
            for (int count = 0; count < 1024; count++)
            {
                object message = Read();
                if (!object.Equals(Json.Get(message, "method"), "account/login/completed")) continue;
                object parameters = Json.Get(message, "params");
                if (!object.Equals(Json.Get(parameters, "loginId"), loginId)) continue;
                bool success = object.Equals(Json.Get(parameters, "success"), true);
                if (!success) throw new IOException("cli sign-in failed");
                return;
            }
            throw new IOException("cli sign-in completion missing");
        }

        object Read()
        {
            var line = new StringBuilder();
            while (line.Length < json.MaxJsonLength)
            {
                int next = job.Output.Read();
                if (next < 0) throw new EndOfStreamException("cli output ended");
                if (next == '\n') return json.DeserializeObject(line.ToString());
                line.Append((char)next);
            }
            throw new IOException("cli rpc response too large");
        }
    }

    sealed class CliPortBusyException : IOException { }
}
