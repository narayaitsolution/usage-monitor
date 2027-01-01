using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsageMonitor
{
    sealed class GeminiLoginForm : DarkForm
    {
        const int MaxCallbackLength = 8192;
        readonly WebAccount account;
        readonly bool newAccount;
        readonly UsageDispatch usage;
        readonly Func<Task> cleanup;
        readonly Action<string> confirm;
        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly TextBox url, paste;
        readonly Button open, copy, connect;
        readonly Label status;
        TaskCompletionSource<string> pasted;
        bool running = true, closeRequested, saving;

        public Task Finished { get; private set; }
        public bool SignedIn { get; private set; }

        public GeminiLoginForm(WebAccount account, bool newAccount, UsageDispatch usage,
            Func<Task> cleanup, Action<string> confirm)
            : base(L.T("Login lewat browser: ", "Sign in with your browser: ") + account.Provider.Title)
        {
            this.account = account;
            this.newAccount = newAccount;
            this.usage = usage;
            this.cleanup = cleanup;
            this.confirm = confirm;
            Begin();
            AddText(L.T("Buka atau salin tautan ke browser pilihan, lalu login.",
                "Open or copy the link to any browser and sign in."), BodyFont, Fg, 8);
            url = AddBox("", 30, false, 8);
            url.TabStop = true;
            var browserButtons = AddButtons(L.T("Buka", "Open"), L.T("Salin", "Copy"));
            open = browserButtons[0];
            copy = browserButtons[1];
            open.Click += delegate { BrowserAction(() => Process.Start(url.Text)); };
            copy.Click += delegate { BrowserAction(() => Clipboard.SetText(url.Text)); };
            y += Sc(14);
            AddText(L.T("Jika belum tersambung, tempel alamat lengkap http://localhost dari browser.",
                "If sign-in is still pending, paste the full http://localhost address from your browser."), BodyFont, Fg, 8);
            paste = AddBox("", 50, true, 8);
            paste.ReadOnly = false;
            paste.TabStop = true;
            paste.MaxLength = MaxCallbackLength + 1;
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
            status.Text = L.T("Menyiapkan login Gemini…", "Preparing Gemini sign-in…");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(closing.Token, account.Removed.Token))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                try { await Authenticate(timeout.Token); }
                catch (Exception error)
                {
                    if (!closeRequested) ShowFailure(error, timeout.IsCancellationRequested);
                }
            }
            EnableInput(false);
            url.Clear();
            paste.Clear();
            pasted = null;
            if (!SignedIn && newAccount) await cleanup();
            running = false;
            if (SignedIn || closeRequested) Close();
        }

        void ShowFailure(Exception error, bool timedOut)
        {
            if (timedOut)
                status.Text = L.T("Waktu login habis.", "Sign-in timed out.");
            else if (error is FileNotFoundException)
                status.Text = L.T("agy belum terpasang.", "agy is not installed.");
            else
                status.Text = L.T("Login gagal. Tutup dan coba lagi.", "Sign-in failed. Close this window and try again.");
        }

        async Task Authenticate(CancellationToken token)
        {
            await usage.WaitForProfile(account);
            token.ThrowIfCancellationRequested();
            List<string> candidates = await usage.GeminiCandidates();
            token.ThrowIfCancellationRequested();
            if (candidates.Count == 0)
            {
                status.Text = L.T("Kredensial Gemini tidak ditemukan di agy.", "Gemini credentials were not found in agy.");
                return;
            }

            var oauth = new GeminiOAuth(candidates, token);
            var session = await Task.Run(() => oauth.PrepareSignIn(), token);
            GeminiOAuthResult result;
            try
            {
                token.ThrowIfCancellationRequested();
                url.Text = session.AuthUrl;
                EnableInput(true);
                status.Text = L.T("Menunggu login di browser…", "Waiting for sign-in in your browser…");
                result = await ReceiveCallback(oauth, session, token);
            }
            finally { GeminiOAuth.CloseSession(session); }

            token.ThrowIfCancellationRequested();
            EnableInput(false);
            string email = WebAccount.ValidEmail(result.Email);
            if (!Succeeded(result) || email == null)
            {
                ShowFailure(null, false);
                return;
            }
            await Save(result, email, token);
        }

        async Task<GeminiOAuthResult> ReceiveCallback(GeminiOAuth oauth, GeminiOAuth.SignInSession session, CancellationToken token)
        {
            while (true)
            {
                pasted = new TaskCompletionSource<string>();
                using (var listening = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var loopback = Task.Run(() => oauth.AcceptCallback(session, listening.Token));
                    var completed = await Task.WhenAny(loopback, pasted.Task);
                    if (completed == loopback)
                    {
                        return await loopback;
                    }

                    string address = await pasted.Task;
                    // A browser callback may already be exchanging the same code.
                    listening.Cancel();
                    var browserResult = await loopback;
                    token.ThrowIfCancellationRequested();
                    if (Succeeded(browserResult)) return browserResult;
                    var pastedResult = await Task.Run(() => oauth.CompleteFromPaste(session, address), token);
                    if (Succeeded(pastedResult)) return pastedResult;
                    token.ThrowIfCancellationRequested();
                    connect.Enabled = true;
                    status.Text = L.T("Alamat tidak cocok atau login gagal. Coba lagi.",
                        "Address did not match or sign-in failed. Try again.");
                }
            }
        }

        async Task Save(GeminiOAuthResult result, string email, CancellationToken token)
        {
            saving = true;
            await Task.Run(() =>
            {
                string folder = AccountStore.GeminiDirectory(account.Id);
                if (newAccount || !Directory.Exists(folder)) CliProfile.Create(folder);
                else CliProfile.RequirePrivate(folder);
                AccountPaths.Child(folder, "gemini-token.json.tmp");
                var store = new GeminiTokenStore
                {
                    Email = email, RefreshToken = result.RefreshToken, AccessToken = result.AccessToken,
                    Expiry = result.Expiry, ClientSecret = result.ClientSecret
                };
                store.Save(folder);
            }, token);
            if (newAccount) token.ThrowIfCancellationRequested();
            confirm(email);
            SignedIn = true;
        }

        static bool Succeeded(GeminiOAuthResult result)
        {
            return result.Error == null && !string.IsNullOrEmpty(result.RefreshToken)
                && !string.IsNullOrEmpty(result.AccessToken) && !string.IsNullOrEmpty(result.ClientSecret);
        }

        void Connect(object sender, EventArgs args)
        {
            if (pasted == null || !connect.Enabled) return;
            string address = paste.Text;
            paste.Clear();
            if (address.Length > MaxCallbackLength || string.IsNullOrWhiteSpace(address))
            {
                status.Text = L.T("Tempel alamat login lengkap.", "Paste the full sign-in address.");
                return;
            }
            connect.Enabled = false;
            status.Text = L.T("Menyambungkan…", "Connecting…");
            pasted.TrySetResult(address.Trim());
        }

        void BrowserAction(Action action)
        {
            try { action(); }
            catch (Exception)
            {
                status.Text = L.T("Tindakan gagal. Salin tautan secara manual.", "Action failed. Copy the link manually.");
            }
        }

        void EnableInput(bool enabled)
        {
            open.Enabled = copy.Enabled = connect.Enabled = paste.Enabled = enabled;
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            if (running)
            {
                args.Cancel = true;
                closeRequested = true;
                EnableInput(false);
                if (!saving || newAccount)
                {
                    status.Text = L.T("Membatalkan…", "Cancelling…");
                    closing.Cancel();
                }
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
