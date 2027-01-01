using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace UsageMonitor
{
    /// Window for the router's Base URL and API key.
    class RouterForm : DarkForm
    {
        public event EventHandler Changed;
        readonly TextBox url, key;
        readonly Label status;
        readonly Button test;

        public RouterForm() : base("Router API")
        {
            Begin();
            AddText(L.T("Router OpenAI compatible", "OpenAI-compatible router"), TitleFont, Fg, 10);
            AddText("Base URL", BoldFont, Fg, 4);
            url = Input(RouterConfig.BaseUrl.Length > 0 ? RouterConfig.BaseUrl + "/v1" : "https://kenari.id/v1");
            AddText("API Key", BoldFont, Fg, 4);
            key = Input("");
            key.UseSystemPasswordChar = true;
            AddText(RouterConfig.Configured
                        ? L.T("Key sudah tersimpan. Kosongkan jika tidak ingin mengganti.", "A key is saved. Leave empty to keep it.")
                        : L.T("Key disimpan terenkripsi di komputer ini.", "The key is stored encrypted on this computer."),
                    SmallFont, Muted, 8);
            AddText(L.T("Cek usage didukung untuk kenari.id dan router dengan endpoint /v1/dashboard/billing.",
                        "Usage is supported for kenari.id and routers with /v1/dashboard/billing endpoints."), SmallFont, Muted, 10);
            status = AddText("", SmallFont, Muted, 10, 52);
            Button[] b = AddButtons(L.T("Simpan", "Save"), L.T("Tes koneksi", "Test"), L.T("Hapus", "Remove"), L.T("Tutup", "Close"));
            b[0].Click += delegate { Save(); };
            test = b[1];
            test.Click += delegate { Test(); };
            b[2].Enabled = RouterConfig.BaseUrl.Length > 0;
            b[2].Click += delegate { if (RemoveConfiguration(this)) { Notify(); Close(); } };
            b[3].Click += delegate { Close(); };
            AcceptButton = b[0];
            End();
        }

        TextBox Input(string text)
        {
            TextBox t = AddBox(text, 0, false, 10);
            t.ReadOnly = false;
            t.TabStop = true;
            return t;
        }

        void Notify() { if (Changed != null) Changed(this, EventArgs.Empty); }

        internal static bool RemoveConfiguration(IWin32Window owner)
        {
            try { RouterConfig.Clear(); return true; }
            catch (Exception)
            {
                MessageBox.Show(owner, L.T("Konfigurasi router belum terhapus.", "Router configuration could not be fully removed."),
                    AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        /// Validated input. The saved key is only reused for the same server, never sent to a new one.
        bool Read(out string baseUrl, out string apiKey)
        {
            baseUrl = RouterConfig.Normalize(url.Text);
            apiKey = key.Text.Trim();
            if (baseUrl == null) { SetStatus(L.T("Base URL harus diawali https://", "The Base URL must start with https://"), ErrColor); return false; }
            if (apiKey.Length == 0 && baseUrl == RouterConfig.BaseUrl) apiKey = RouterConfig.ApiKey;
            if (apiKey.Length == 0 || apiKey.Any(c => c <= ' ' || c > '~'))
            {
                SetStatus(L.T("Isi API Key yang valid.", "Enter a valid API key."), ErrColor);
                return false;
            }
            return true;
        }

        void SetStatus(string text, Color c) { status.Text = text; status.ForeColor = c; }

        void Save()
        {
            string u, k;
            if (!Read(out u, out k)) return;
            RouterConfig.Save(u, k);
            Notify();
            Close();
        }

        void Test()
        {
            string u, k;
            if (!Read(out u, out k)) return;
            test.Enabled = false;
            SetStatus(L.T("Menghubungi router…", "Contacting the router…"), Muted);
            RunAsync(() => Fetcher.FetchRouter(u, k), (r, ex) =>
            {
                test.Enabled = true;
                if (ex != null || r.Error != null) { SetStatus(ex != null ? ex.Message : r.Error, ErrColor); return; }
                var lines = r.Rows().Select(w => w.Label + ": " + (w.Percent.HasValue ? Math.Round(w.Percent.Value) + "%" : "-"))
                             .Concat(r.Infos).Take(3).ToArray();
                SetStatus("✓ " + string.Join("\n", lines), Ok);
            });
        }
    }
}
