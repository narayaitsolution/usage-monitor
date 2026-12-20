# Usage Monitor — macOS

Aplikasi menu bar macOS untuk memantau usage **Claude** (`claude` CLI) dan **ChatGPT** (Codex CLI), jendela 5 jam & 7 hari, serta kuota mingguan **Antigravity** (`agy` CLI).

- **Klik icon** di menu bar → popover berisi usage 5 jam & 7 hari, waktu reset, plan, email, tombol **♥** (donatur), **↻** (refresh), **ⓘ** (tentang & update), dan **⚙** (pengaturan: menu yang sama dengan klik kanan), opsi *Jalankan saat login*, dan Keluar.
- **Klik kanan** (atau Control+klik) → menu: Refresh, **Tampilkan akun** (centang Claude, ChatGPT, dan/atau Antigravity), Jalankan saat login, **Bahasa** (Ikuti sistem / Bahasa Indonesia / English), Donatur & donasi…, Tentang & update…, Keluar.
  - Pilihan akun hanya berisi CLI yang terpasang di Mac ini. Minimal satu akun harus tercentang. Pilihan disimpan di UserDefaults.
- **Hover** → ringkasan usage.
- Icon berisi 2 bar mini (5h, 7d) per akun yang ditampilkan (Antigravity: 1 bar per grup model, maks. 2), urut Claude, ChatGPT, Antigravity.
- Warna bar: 🟢 < 50% · 🟠 50–75% · 🔴 > 75%. Notifikasi saat usage ≥ 90%.
- Refresh otomatis tiap 5 menit.
- **Cek update** dari GitHub Releases setiap aplikasi dibuka, dan manual lewat **ⓘ → Periksa update**. Saat tombol **Update** diklik, versi aplikasi dibandingkan lagi dengan versi terbaru di GitHub: jika sama, tidak ada yang diunduh; jika GitHub lebih baru, update ditawarkan dan diunduh. Versi baru diunduh ke folder Downloads (file rilis `-macos.zip`/`.dmg`, atau kode sumber jika rilis tidak menyertakannya); ganti `UsageMonitor.app` secara manual. **Skip** menyembunyikan tawaran untuk versi tersebut.

## Router API (OpenAI compatible)

Klik kanan icon → **Router API…** → isi Base URL (mis. `https://kenari.id/v1`) dan API Key → **Tes koneksi** → **Simpan**. Untuk kenari.id paket langganan menampilkan bar kuota paket (saldo sebagai teks), PAYG hanya bar saldo; setelah top up klik **↺ Reset bar saldo** (ada konfirmasi). Key disimpan di Keychain. Karena aplikasi hanya ditandatangani ad-hoc, macOS bisa meminta izin Keychain lagi setelah build ulang. Detail: [README utama](../README.md#router-api-openai-compatible).

## Persyaratan

- macOS 12 (Monterey) atau lebih baru.
- Xcode Command Line Tools: `xcode-select --install`
- `claude` CLI login dengan akun langganan (Pro/Max), Codex CLI login dengan **Sign in with ChatGPT**, `agy` login dengan akun Google (login dibaca dari Keychain, item `gemini` / akun `antigravity`).

## Build & jalankan

```sh
chmod +x build.sh
./build.sh
open UsageMonitor.app
```

Untuk tes tanpa GUI:

```sh
UsageMonitor.app/Contents/MacOS/UsageMonitor --test
```

Salin `UsageMonitor.app` ke `/Applications` jika ingin, lalu aktifkan **Jalankan saat login** dari popover. Opsi ini menulis `~/Library/LaunchAgents/com.usagemonitor.app.plist` yang menunjuk ke lokasi aplikasi saat itu. Jika aplikasi dipindah, matikan lalu aktifkan lagi opsinya.

## Catatan

- **Kredensial Claude di macOS ada di Keychain** (item `Claude Code-credentials`), dibaca lewat `/usr/bin/security`. Jika macOS meminta izin akses Keychain, pilih **Always Allow**. Jika tidak ada di Keychain, aplikasi membaca `~/.claude/.credentials.json`.
- Kredensial Codex dibaca dari `~/.codex/auth.json` (atau `$CODEX_HOME`). Jika Codex dikonfigurasi menyimpan kredensial di keyring (`cli_auth_credentials_store = "keyring"`), versi ini belum mendukungnya.
- Variabel `CLAUDE_CONFIG_DIR` / `CODEX_HOME` hanya terbaca jika aplikasi dijalankan dari terminal. Aplikasi yang dibuka dari Finder tidak mewarisi environment shell.
- Aplikasi tidak ditandatangani dengan Developer ID. Jika `UsageMonitor.app` diunduh dari internet dan diblokir Gatekeeper: klik kanan → **Open**, atau `xattr -dr com.apple.quarantine UsageMonitor.app`.
