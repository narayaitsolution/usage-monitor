using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace UsageMonitor
{
    static class UsageDiagnostics
    {
        public static void Parse(string input, string service, string output)
        {
            var report = new StringBuilder();
            try
            {
                ProviderStatus status = UsageDispatch.ParseFile(input, service);
                report.AppendLine(status.Name + " plan=" + status.Plan + " account=" + status.Account + " error=" + status.Error);
                foreach (var row in status.Rows())
                    report.AppendLine("  " + row.Label + ": " + row.Percent + "% | " + PopupForm.ResetText(row.ResetAt)
                        + " | " + PopupForm.ShortReset(row.ResetAt));
                foreach (string info in status.Infos) report.AppendLine("  " + info);
            }
            catch (Exception)
            {
                Environment.ExitCode = 1;
                report.AppendLine("error: invalid usage file or service");
            }
            File.WriteAllText(output, report.ToString());
        }

    }
}
