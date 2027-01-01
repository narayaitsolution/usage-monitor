using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace UsageMonitor
{
    static class AccountDiagnostics
    {
        const string Id = "0123456789abcdef0123456789abcdef";
        const string Second = "1123456789abcdef0123456789abcdef";
        const string Gemini = "4123456789abcdef0123456789abcdef";

        public static void Test(string output)
        {
            var report = new List<string>();
            try
            {
                string[] defaults = { "claude", "codex", "router", "web-" + Id };
                var order = AccountOrder.Apply("router,unknown,router,claude", defaults);
                Require(order.SequenceEqual(new[] { "router", "claude", "codex", "web-" + Id }), "order unknown duplicate missing new");
                Require(AccountOrder.Apply(null, defaults).SequenceEqual(defaults), "default order");
                var visible = new[] { "router", "codex", "web-" + Id };
                Require(AccountOrder.Move(order, visible, "router", 2).SequenceEqual(new[] { "codex", "claude", "web-" + Id, "router" }), "move retains absent position");
                Require(AccountOrder.Move(order, visible, "router", -1).SequenceEqual(order), "move at start");
                Require(AccountOrder.Move(order, visible, "web-" + Id, 3).SequenceEqual(order), "move at end");
                report.Add("ordering and moves: PASS");
                Require(AccountOrder.MayDelete("router", false) && AccountOrder.MayDelete("web-" + Id, false)
                    && !AccountOrder.MayDelete("web-" + Id, true) && !AccountOrder.MayDelete("router", true)
                    && !AccountOrder.MayDelete("claude", false) && !AccountOrder.MayDelete("web-bad", false), "may-delete");
                report.Add("may-delete: PASS");
                string json = "{\"accounts\":[{\"id\":\"" + Id + "\",\"service\":\"claude\",\"kind\":\"cli\",\"email\":\"a@b.c\"},"
                    + "{\"id\":\"" + Second + "\",\"service\":\"chatgpt\",\"kind\":\"cli\",\"email\":\"b@b.c\"},"
                    + "{\"id\":\"" + Gemini + "\",\"service\":\"gemini\",\"kind\":\"gemini\"},"
                    + "{\"id\":\"bad\",\"kind\":\"cli\"},{\"id\":\"" + Id + "\",\"service\":\"claude\",\"kind\":\"cli\"},"
                    + "{\"id\":\"2123456789abcdef0123456789abcdef\",\"service\":\"claude\",\"kind\":\"web\"},null],"
                    + "\"pending\":[\"cli:3123456789abcdef0123456789abcdef\",\"gemini:3123456789abcdef0123456789abcdef\",\"bad\"]}";
                var store = new AccountStore(null, json);
                var storedIds = store.Accounts.Select(a => a.Provider.Id).ToArray();
                Require(storedIds.SequenceEqual(new[] { "web-" + Id, "web-" + Second, "web-" + Gemini }), "stored account ids");
                Require(store.Accounts.First().Email == "a@b.c", "stored email");
                Require(store.Accounts.Select(a => Path.Combine(AccountStore.ProfileParts(a.Kind, a.Id)))
                    .SequenceEqual(new[] { Path.Combine("cli", Id), Path.Combine("cli", Second), Path.Combine("gemini", Gemini) }),
                    "stored profile folders");
                Require(new HashSet<string>(store.PendingIds).SetEquals(new[] {
                    "cli:3123456789abcdef0123456789abcdef", "gemini:3123456789abcdef0123456789abcdef" }), "stored pending cleanup");
                report.Add("stored format and bad entries: PASS");
                Require(AccountOrder.MayDelete(storedIds[2], false) && !AccountOrder.MayDelete(storedIds[2], true), "gemini may-delete");
                Require(AccountOrder.Move(storedIds, storedIds, storedIds[2], 0)
                    .SequenceEqual(new[] { storedIds[2], storedIds[0], storedIds[1] }), "gemini order");
                report.Add("gemini deletion and ordering: PASS");
            }
            catch (Exception error)
            {
                report.Add("FAIL: " + error.Message);
                Environment.ExitCode = 1;
            }
            File.WriteAllLines(output, report);
        }

        static void Require(bool condition, string scenario)
        {
            if (!condition) throw new InvalidDataException(scenario);
        }

        public static void Preview(string output)
        {
            var accounts = new[] {
                new ProviderDef { Id = "claude", Title = "Claude", MenuTitle = "claude-cli", Accent = Color.Coral },
                new ProviderDef { Id = "web-" + Id, Title = "ChatGPT", MenuTitle = "ChatGPT (demo@example.com)", Accent = Color.SeaGreen },
                new WebAccount(Gemini, "gemini", "demo@example.com", null).Provider,
                new ProviderDef { Id = "codex", Title = "ChatGPT", MenuTitle = "codex-cli", Accent = Color.SeaGreen },
                new ProviderDef { Id = "antigravity", Title = "Antigravity", MenuTitle = "agy-cli", Accent = Color.DodgerBlue },
                new ProviderDef { Id = "router", Title = "Router API", MenuTitle = "Router", Accent = Color.Goldenrod }
            };
            using (var form = new ManageAccountsForm())
            {
                form.SetAccounts(accounts, accounts.Take(3), d => d.Id.StartsWith("web-", StringComparison.Ordinal)
                    ? "demo@example.com" : d.Id == "router" ? "API" : "CLI");
                form.Show();
                Application.DoEvents();
                using (var bitmap = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    bitmap.Save(output, ImageFormat.Png);
                }
                form.Close();
            }
        }
    }
}
