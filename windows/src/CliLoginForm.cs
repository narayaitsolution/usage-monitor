using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsageMonitor
{
    sealed class CliLoginForm : DarkForm
    {
        readonly WebAccount account;
        readonly bool newAccount;
        readonly Func<Task> waitForUsage;
        readonly Func<Task> cleanup;
        readonly Action save;
        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly TextBox url, paste;
        readonly Button copy, open, connect;
        readonly Label status;
        CliCallback callback;
        Action<string> submit;
        Task pasteWork;
        bool closeRequested, running = true;

        public Task Finished { get; private set; }
        public bool SignedIn { get; private set; }

        public CliLoginForm(WebAccount account, bool newAccount, Func<Task> waitForUsage, Func<Task> cleanup, Action save)
            : base(L.T("Login lewat browser: ", "Sign in with your browser: ") + account.Provider.Title)
        {
            this.account = account;
            this.newAccount = newAccount;
            this.waitForUsage = waitForUsage;
            this.cleanup = cleanup;
            this.save = save;
            Begin();
            AddText(L.T("Buka atau salin tautan ke browser pilihan, lalu login.", "Open or copy the link to any browser and sign in."), BodyFont, Fg, 8);
            url = AddBox("", 30, false, 8);
            url.TabStop = true;
            var browserButtons = AddButtons(L.T("Buka", "Open"), L.T("Salin", "Copy"));
            open = browserButtons[0];
            copy = browserButtons[1];
            open.Click += delegate { BrowserAction(() => Process.Start(callback.SignInUrl.AbsoluteUri)); };
            copy.Click += delegate { BrowserAction(() => Clipboard.SetText(callback.SignInUrl.AbsoluteUri)); };
            y += Sc(14);
            AddText(account.Service == "chatgpt"
                ? L.T("Jika belum tersambung, tempel alamat lengkap http://localhost:1455/… dari browser.",
                    "If sign-in is still pending, paste the full http://localhost:1455/… address from your browser.")
                : L.T("Tempel kode yang ditampilkan di browser setelah login.",
                    "Paste the code shown in your browser after signing in."), BodyFont, Fg, 8);
            paste = AddBox("", 50, true, 8);
            paste.ReadOnly = false;
            paste.TabStop = true;
            paste.MaxLength = CliCallback.MaxInput + 1;
            var actions = AddButtons(L.T("Sambungkan", "Connect"), L.T("Batal", "Cancel"));
            connect = actions[0];
            connect.Click += Connect;
            actions[1].Click += delegate { Close(); };
            y += Sc(12);
            status = AddText("", BodyFont, Muted, 0, 55);
            EnableInput(false);
            End();
        }

        protected override void OnShown(EventArgs args)
        {
            base.OnShown(args);
            Finished = SignIn();
        }

        async Task SignIn()
        {
            status.Text = L.T("Memulai CLI…", "Starting CLI…");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    await waitForUsage();
                    timeout.Token.ThrowIfCancellationRequested();
                    string folder = AccountStore.CliDirectory(account.Id);
                    await Task.Run(() =>
                    {
                        if (newAccount || !Directory.Exists(folder)) CliProfile.Create(folder);
                        else CliProfile.RequirePrivate(folder);
                        CliLogin.Run(account, account.Service, folder, timeout.Token, Ready);
                    });
                    timeout.Token.ThrowIfCancellationRequested();
                    save();
                    SignedIn = true;
                }
                catch (Exception error)
                {
                    status.Text = timeout.IsCancellationRequested
                        ? L.T("Waktu login habis.", "Sign-in timed out.")
                        : error is CliPortBusyException
                            ? L.T("Port lokal 1455 sedang dipakai.", "Local port 1455 is in use.")
                            : L.T("Login gagal. Tutup dan coba lagi.", "Sign-in failed. Close this window and try again.");
                }
                EnableInput(false);
                url.Clear();
                paste.Clear();
                if (pasteWork != null)
                {
                    timeout.Cancel();
                    await pasteWork;
                }
            }
            if (!SignedIn && newAccount) await cleanup();
            running = false;
            if (SignedIn || closeRequested) Close();
        }

        bool Ready(CliCallback address, Action<string> send)
        {
            BeginInvoke((MethodInvoker)delegate
            {
                if (!running || closeRequested) return;
                callback = address;
                submit = send;
                url.Text = address.SignInUrl.AbsoluteUri;
                EnableInput(true);
                status.Text = L.T("Menunggu login di browser…", "Waiting for sign-in in your browser…");
            });
            return true;
        }

        void Connect(object sender, EventArgs args)
        {
            if (callback == null || submit == null || !connect.Enabled) return;
            string validated = callback.Validate(paste.Text);
            paste.Clear();
            if (validated == null)
            {
                status.Text = L.T("Alamat atau kode tidak cocok dengan login ini.", "Address or code does not match this sign-in.");
                return;
            }
            connect.Enabled = false;
            status.Text = L.T("Menyambungkan…", "Connecting…");
            pasteWork = Submit(validated);
        }

        async Task Submit(string validated)
        {
            try
            {
                Action<string> send = submit;
                await Task.Run(() => send(validated));
            }
            catch (Exception)
            {
                if (running && paste.Enabled && !closeRequested)
                {
                    connect.Enabled = true;
                    status.Text = L.T("Gagal menyambungkan. Coba tempel lagi.", "Could not connect. Try pasting again.");
                }
            }
        }

        void BrowserAction(Action action)
        {
            if (callback == null) return;
            try { action(); }
            catch (Exception)
            {
                status.Text = L.T("Tindakan gagal. Salin tautan secara manual.", "Action failed. Copy the link manually.");
            }
        }

        void EnableInput(bool enabled)
        {
            copy.Enabled = open.Enabled = connect.Enabled = paste.Enabled = enabled;
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            if (running)
            {
                args.Cancel = true;
                closeRequested = true;
                EnableInput(false);
                status.Text = L.T("Membatalkan…", "Cancelling…");
                closing.Cancel();
            }
            base.OnFormClosing(args);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (running) closing.Cancel();
                else closing.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
