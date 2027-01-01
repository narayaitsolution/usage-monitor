# Usage Monitor

A small system tray / menu bar app that shows the usage limits of your **Claude**, **ChatGPT** and **Antigravity** accounts, read from the CLIs you are already signed in to, and the usage of an **API key** on an OpenAI-compatible router:

| Account | Sign in with | Shows |
|---|---|---|
| **Claude** | [`claude` CLI (Claude Code)](https://docs.anthropic.com/en/docs/claude-code), Pro/Max plan | 5-hour and 7-day limits, extra model limits, limit resets |
| **ChatGPT** | [Codex CLI](https://github.com/openai/codex), *Sign in with ChatGPT* | 5-hour and 7-day limits, usage limit resets |
| **Antigravity** | Antigravity CLI (`agy`), Google account | Weekly quota per model group (e.g. `7 days · Claude & GPT`, `7 days · Gemini`) |
| **Router API** | Base URL + API key, right-click → *Router API…* | [kenari.id](https://kenari.id): plan quota, balance bar (spent vs. spent + remaining, last 365 days; reset button for after a top up). Other routers: only those with `/v1/dashboard/billing` endpoints |

Available for **Windows**, **macOS** and **Linux**. CLI cards are shown for the CLIs installed on your computer. The router card appears after you set it up.

## Features

- Mini usage bars in the tray icon; click it for details with reset times, plan and email.
- Colors by usage: 🟢 under 50% · 🟠 50–75% · 🔴 over 75%. Notification at 90%.
- Auto refresh every 5 minutes, with back-off when the server rate-limits (HTTP 429).
- Built-in update check from [GitHub Releases](https://github.com/narayaitsolution/usage-monitor/releases).
- English and Bahasa Indonesia (follows the system language by default).
- Optional start at login.

| Platform | Folder | Built with | Status |
|---|---|---|---|
| Windows 10 (1903+) / 11 | [`windows/`](windows/) | C# WinForms, built-in .NET Framework 4.8 | ✅ Tested |
| macOS 12+ | [`macos/`](macos/) | Swift + SwiftUI | ⚠️ Not tested on a Mac |
| Linux (GTK desktop) | [`linux/`](linux/) | Python 3 + GTK AppIndicator | ⚠️ GUI not tested |

### Accounts in v5.0 (Windows only for now)

- The **Web accounts** submenu lets you monitor several accounts each for Claude, ChatGPT and Gemini. Copy the sign-in URL, approve access in any browser where you're already signed in, then paste the code or localhost address back into the app. Claude and ChatGPT use their official CLI sign-in flows. Gemini uses Google sign-in.
- The **CLI apps** submenu groups the existing `claude-cli`, `codex-cli` and `agy-cli` cards.
- The **Manage accounts** window lets you reorder accounts by dragging and dropping or using the up/down buttons. Untick an account to make it inactive before deleting it.
- **Gemini / Google:** Users have reported Google account suspensions after using third-party quota readers. Use a non-critical account.

## Install

All files are on the [latest release](https://github.com/narayaitsolution/usage-monitor/releases/latest) page.

### Windows 10 (1903+) / 11

No SDK or runtime to install.

**Download:** get `UsageMonitor.exe` from the latest release, put it in a folder of your choice and double-click it. Turn on **Run at Windows startup** from the right-click menu. The file is not code signed, so SmartScreen may warn: *More info* → *Run anyway*.

**Or build from source** (needs Git):

```cmd
git clone https://github.com/narayaitsolution/usage-monitor.git
cd usage-monitor\windows
build.cmd install
```

This builds `UsageMonitor.exe`, enables start at login and runs it. To update, run `git pull` and `build.cmd install` again.

### macOS 12+

Built from source on your Mac:

```sh
xcode-select --install        # once, if you don't have the Command Line Tools
git clone https://github.com/narayaitsolution/usage-monitor.git
cd usage-monitor/macos
./build.sh
cp -R UsageMonitor.app /Applications/
open /Applications/UsageMonitor.app
```

The icon appears in the menu bar. Turn on **Run at login** in its popup. To update, run `git pull` and `./build.sh`, then copy the app again.

### Linux (GTK desktop)

1. Install the dependencies:

   ```sh
   # Ubuntu / Debian / Mint
   sudo apt install python3-gi gir1.2-gtk-3.0 gir1.2-ayatanaappindicator3-0.1 libnotify-bin libsecret-tools
   # Fedora
   sudo dnf install python3-gobject gtk3 libayatana-appindicator-gtk3 libnotify libsecret
   # Arch
   sudo pacman -S python-gobject gtk3 libayatana-appindicator libnotify libsecret
   ```

2. Download `usagemonitor.py` and `usagemonitor.svg` from the latest release into one folder (or clone the repository), then run it:

   ```sh
   mkdir -p ~/.local/share/usagemonitor && cd ~/.local/share/usagemonitor
   curl -LO https://github.com/narayaitsolution/usage-monitor/releases/latest/download/usagemonitor.py
   curl -LO https://github.com/narayaitsolution/usage-monitor/releases/latest/download/usagemonitor.svg
   python3 usagemonitor.py &
   ```

3. Turn on **Run at login** from the tray menu. GNOME (other than Ubuntu) needs the *AppIndicator and KStatusNotifierItem Support* extension.

See the README in each platform folder for details.

## Router API (OpenAI-compatible)

Open **Router API…** (right-click the tray icon; on Linux, the tray menu), enter the **Base URL** (e.g. `https://kenari.id/v1`) and your **API key**, press **Test**, then **Save**.

The OpenAI API has no usage endpoint for API keys, so this works only with:

- **[kenari.id](https://kenari.id)**: with a subscription, the plan quota bars (5 hours, 7 days, 30 days) and the balance as text; pay as you go, the balance bar only. A coupon gets its own bar.
- Routers with `/v1/dashboard/billing/subscription` and `/usage` (e.g. One API / New API). Not tested against a real server.

**Balance bar (pay as you go):** spent ÷ (spent + remaining balance), where *spent* is what was paid from the balance in the last 365 days. After a top up, press **↺ Reset balance bar** and confirm: the bar restarts at 0% and spending is counted from that moment.

Use an unrestricted key: a key with a model, spending or token limit cannot read the balance and quota.

The key is stored on your computer (Windows: encrypted with DPAPI; macOS: Keychain; Linux: `~/.config/usagemonitor/router.json`, readable by your user only) and is sent only to the Base URL you entered.

## Privacy

For existing CLI cards, Usage Monitor **reads** the sign-in tokens saved by each CLI and asks the same servers the CLIs use. Those tokens are never changed, refreshed or sent anywhere else. A router API key is sent only to that router. There is no telemetry.

The usage endpoints are not officially documented, and requests identify as the official CLI (`claude-cli`, `agy`), so this may stop working at any time. Use at your own risk.

If a CLI card's token has expired, run `claude`, `codex` or `agy` once and the app recovers on its own.

## Donations

Usage Monitor is free and open source, and accepts donations. Use the **♥** button in the app or the [donation page](https://lynk.id/narayait/rp8r1z3rop0w/checkout). The donor list is loaded from GitHub when the window opens and is not stored on your computer.

## License

Copyright © 2026 **Naraya IT Solution**. Released under the [MIT License](LICENSE).

Usage Monitor is an independent project, **not affiliated** with Anthropic, OpenAI or Google. "Claude" is a trademark of Anthropic; "ChatGPT" and "Codex" are trademarks of OpenAI; "Antigravity" and "Gemini" are trademarks of Google.
