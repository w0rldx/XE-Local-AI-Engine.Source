# FAQ & troubleshooting

Common problems and questions. If your issue isn't here,
[open an issue](https://github.com/w0rldx/XE-Local-AI-Engine.Source/issues/new/choose) — and please tell me, because a missing entry is worth
fixing.

**Jump to:** [Installing](#installing--starting) · [Windows warnings](#windows-security-warnings) ·
[Models](#models--performance) · [Using it](#using-the-app) · [Data & privacy](#data-privacy--reset) ·
[Updating](#updating) · [General questions](#general-questions)

---

## Installing & starting

### The releases page shows nothing / I get a 404
This repository is public, so you don't need to sign in or be invited to see it. A 404 here usually
means a bad or outdated link — double-check you're using [the Releases page](https://github.com/w0rldx/XE-Local-AI-Engine.Source/releases)
directly. If it's still not loading, it may be a temporary GitHub outage; try again shortly, or
[open an issue](https://github.com/w0rldx/XE-Local-AI-Engine.Source/issues/new/choose).

### I downloaded it but there's no `.exe` inside
You almost certainly clicked the green **`<> Code`** button, which downloads this repository's
**source code** rather than the packaged app.

Go back to the [Releases page](https://github.com/w0rldx/XE-Local-AI-Engine.Source/releases), expand **Assets**, and take
`XE-Local-AI-Engine-win-Portable.zip`. → [Full walkthrough](download-from-github.md)

### Which file do I actually run?
**`XE-Local-AI-Engine.exe`** in the **top-level** folder — the one sitting *next to* the `current`
folder.

Velopack's top-level entry selects the current version and preserves the portable update context, so start the app
with it.

**For command-line commands** (`--help`, `--status`, a password reset), use
**`current\XE-Local-AI-Engine.WindowsLauncher.exe`** instead. The top-level exe starts the app but passes back neither
a command's output nor its exit code. Do not start the client DLL directly.

### Nothing happens when I run it — the window flashes and disappears
On the **Windows portable build, this is almost always a missing .NET runtime.** The Windows ZIP is
framework-dependent — it deliberately does **not** bundle .NET — so it needs the **x64 ASP.NET Core Runtime
10.0.16** (or a newer .NET 10 servicing patch) installed on your machine.

> **This can fail _silently_ on the portable build — no message, no log.** If .NET 10 is missing
> **entirely** (for example, you only have .NET 8), the small launcher is itself a .NET 10 program, so it
> can't even start to tell you what's wrong. The window just flashes and closes, and the
> `%LOCALAPPDATA%\XE-Local-AI-Engine\logs` folder stays empty. That isn't a crash in the app — it's the
> .NET runtime not being there.

**The fix:** install the **x64 ASP.NET Core Runtime 10.0** from Microsoft's
[.NET 10 download page](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) — under **Run apps →
ASP.NET Core Runtime**, take the **x64** installer — then start the app again. The SDK and Hosting Bundle
are not required.

**To check what you already have,** open PowerShell and run:

```powershell
dotnet --list-runtimes
```

You need a line beginning `Microsoft.AspNetCore.App 10.0.16` (or higher). If you only see `8.0.x`, or the
command is not found, that is the cause. → [Windows install prerequisites](install-windows.md#before-you-start--install-net-10)

Once .NET 10 is installed, if it still won't start:

- **Is it already running?** Only one copy runs at a time. Starting it again brings the existing
  window back; if the window was hidden, look for the app's icon in the tray near the clock.
- **Look for a startup log.** Recent builds record why the launcher stopped to
  `%LOCALAPPDATA%\XE-Local-AI-Engine\logs\launcher.log` (and `startup-crash.log`). An empty or missing
  `logs` folder points back at the missing-.NET-10 case above.
- If .NET 10 **is** present but ASP.NET Core is missing or older than 10.0.16, the launcher can run: it
  prints the exact requirement in the console and opens the download page — but that console closes fast
  on a double-click, so check the log above too.
- Wait a minute — the first launch is slow and quiet.
- Make sure you extracted the ZIP properly. Running the `.exe` from *inside* the ZIP preview window
  cannot work — Windows shows ZIP contents as if they were a folder, but the app needs its files on
  disk.
- Try extracting to a simpler path such as `C:\Apps\XE-Local-AI-Engine`.

### The first-time setup seems stuck — it's been 20 minutes
After setup, the app downloads the AI engine plus a ~2 GB starter model, so **5–15 minutes is normal**,
and longer on a slow connection. The progress is shown inside the app. If the numbers are still
changing, it's working — leave it alone.

If nothing has moved for **10+ minutes**, check the error shown in the app, your internet connection and
your free disk space, then retry the download from **Models → Installed**. Please don't delete the data
folder to fix this: it holds your account and keys. → [First run, Step 3](first-run.md#step-3--install-a-model)

If it stalls at the same point twice, **please report it** — that's a real bug. The **Export** on the
Diagnostics page bundles the logs for you. → [How to report](feedback.md)

### The app window doesn't open, or shows an error
- **On Windows, an error that says WebView2 is required:** install the Microsoft Edge WebView2 Evergreen
  Runtime. → [How](install-windows.md#also-install-webview2)
- **On Linux, an error that mentions WebKitGTK 4.1:** install your distribution's WebKitGTK 4.1 package.
- **Either way,** starting the app with `--browser` added opens it in your web browser instead, while you
  sort out the window.
- **Any other startup error:** click **Open logs folder** on the error screen and send the newest files
  with your report. → [Log files](feedback.md#log-files)

### It says the port is in use / won't connect
Only run **one copy at a time**. If you're sure none is running:

1. Quit the app (**Quit XE** in the tray menu) and close any terminal you started it from.
2. Delete `desktop-port.txt` from your data folder (paste `%LOCALAPPDATA%\XE-Local-AI-Engine` into
   File Explorer).
3. Start the app again — it picks a fresh port.

### Can I put it on a USB stick or network drive?
It will work but feel broken — models are gigabytes and get read constantly. Use a local disk.

### Can I move the folder after installing?
Yes. Your data lives elsewhere (`%LOCALAPPDATA%\XE-Local-AI-Engine`), so chats and models survive the
move. Windows may show its security warning once more afterwards.

---

## Windows security warnings

### "Windows protected your PC" — I only see "Don't run"
**Click "More info" first.** It's a small text link, not a button, and the **"Run anyway"** button
doesn't appear until you click it.

This catches almost everyone. → [Step-by-step with screenshots](install-windows.md#the-windows-smartscreen-warning)

### Why does this happen at all?
The build is **not code-signed** because the project does not yet have a signing certificate. Signing is planned.
Windows warns about an unfamiliar unsigned program; this states that Windows cannot authenticate the publisher, not
that it found malicious behavior.

### How do I avoid the warning entirely?
Unblock the ZIP **before** extracting: right-click it → **Properties** → tick **Unblock** → **OK**.

That clears the "downloaded from the internet" marker once, instead of letting it spread to every
extracted file. → [Details](install-windows.md#step-2--unblock-the-zip-optional--but-read-this-first)

### There's no "More info" link at all
Some managed machines hide it. Try the Unblock step above, or:

```powershell
Unblock-File "C:\Apps\XE-Local-AI-Engine\XE-Local-AI-Engine.exe"
```

If your computer is managed by an employer or school, SmartScreen may be enforced by policy and cannot
be bypassed. Please use a personal machine rather than fighting your IT department over a beta.

### My antivirus deleted it
Unsigned, brand-new, single-large-executable programs are a shape some scanners distrust by default.

You can add the folder to your antivirus exclusions **if you're comfortable doing that** — and it's
entirely reasonable to decide you'd rather wait for a signed build. Verify the download first if you
like: GitHub publishes a SHA-256 digest beside each release asset.
→ [How to check](download-from-github.md#step-4--verify-sha-256)

### Windows Firewall is asking about a port I don't recognise

Expected, and safe to allow — or to deny.

The app itself runs on `127.0.0.1`. The **model engines run as separate local programs** on their own
loopback ports, and Windows may prompt about those the first time you chat or generate an image:

| Program | Ports |
|---|---|
| llama.cpp (chat/text) | `18100`–`18199` |
| stable-diffusion.cpp (images) | `18200`–`18299` |
| whisper.cpp (transcription) | `18300`–`18399` |

These are **local-only** connections between parts of the app on your own machine — nothing is being
opened to the internet or your network.

> **If you're offered "Private networks" and "Public networks", you can safely untick both.** The app
> only needs loopback, which the firewall doesn't gate. If something then fails to start, tell me.

### Is it safe?
Straight answer: **you are trusting an unsigned build, and you can inspect the source yourself.** The current release
publishes `CHECKSUMS.sha256`, `RELEASE-MANIFEST.json`, and `RELEASE.spdx.json`; they help verify bytes, source binding,
and inventory, but do not authenticate the publisher the way a trusted code signature would. You can also build from
source instead of trusting the binary.

It's also worth being clear about what running it means, because this is true of **any** desktop app
you install: it runs **as you**, with access to your files and your network.

The local-only design (`127.0.0.1`, plus a startup check that shuts the app down if it ever binds a
network-reachable address) stops *other people* reaching it. It does **not** limit what the program
itself can do on your machine. Those are two different questions and I don't want to answer the second
one with the first. → [Full detail](privacy-and-data.md)

**If that's not enough, don't run it.** Waiting for a signed release is a completely sensible decision,
and I would much rather you made it than felt pushed into anything.

---

## Models & performance

### Replies are extremely slow
Most likely you're running on the **CPU** rather than the graphics card.

- **NVIDIA:** install current drivers — the app detects the card through them. No drivers → CPU mode.
- **AMD / Intel:** supported through Vulkan and *should* be accelerated. If yours seems to be running
  on CPU, **please report it** — see below.
- **No GPU:** normal and expected. Use a smaller model (3B or below) and be patient.

> **Note for AMD and Intel users on Windows:** builds before `v0.1.0-rc.5.0` had a bug that silently
> ran these cards on the CPU. **It is fixed from rc.5.0 onward.** If you're on an older build, update.
>
> **Two known gaps remain on AMD/Intel Windows machines:**
>
> 1. The app **cannot yet read how much VRAM those cards have.** Inference still runs on the GPU, but
>    **Models → Recommendations sizes its advice from system RAM instead**, so it is less precise. If a
>    recommended model fails to load, drop one size or one quantization level.
> 2. The app **cannot yet reliably warn you** if it does end up on the CPU.
>
> So if performance seems far worse than expected, please tell me your GPU — that's a useful report.
>
> **On Linux with an AMD or Intel card** the app cannot measure VRAM either, so recommendations are
> sized from system RAM in the same way. Pick a smaller model if one won't load.

### How do I tell whether it's using my GPU?
Open **Models → Recommendations**. Its hardware card shows the GPU the app detected. It warns you with
**"Running on CPU despite a detected GPU"** when the engine could not use your card, and tells you when
only part of a model fits on the GPU.

If the app shows no GPU when you have one, that's worth reporting.

### The starter model gives terrible answers
It's a 3B model chosen to be small and reliable with tools, not to be the best you can run. **Replace it.** The Model
Advisor recommends something appropriate for your hardware, and the difference is dramatic.
→ [How to swap it](first-run.md#step-5--get-a-model-that-is-actually-good)

### A model won't load / out of memory
It's too big for your VRAM or RAM.

- **Lower the context length first.** Context lives in VRAM alongside the model and is usually what
  pushed you over — especially if the same model loaded fine before.
- Pick a **smaller quantization** of the same model (`Q4_K_M` before `Q8_0`) — usually better than
  dropping to a smaller model. Don't go below Q4 unless you have to.
- **Eject** models you're not using under **Models → Loaded** to free memory.
- Don't keep an image model and a large chat model loaded simultaneously.
- Close other GPU-heavy applications, including games and browsers with many tabs.

### Which model should I choose?
Use **Models → Recommendations** in the left sidebar and take the **★ Recommended** pick. It measures your actual hardware. If you
want to understand the numbers, see the [Glossary](glossary.md#parameters-05b-7b-14b-70b).

### A download failed or got stuck
Retry it — Hugging Face occasionally rate-limits. Check free disk space; models are large. If it fails
repeatedly, please report it with the model name.

### Can I use GGUF models I already have?
**Yes — one file at a time.** Go to **Models → Installed** and click **Import model**, then enter the
full path to a `.gguf` file on this computer. The app previews what it found (size, architecture,
quantization), you confirm the name, and it **copies** the file into its own models folder.

Worth knowing before you start:

- It **copies** rather than moves, so you need free disk space for a second copy. Your original file
  stays where it is; you can delete it afterwards if you want the space back. If there isn't enough
  room, the preview says so instead of failing halfway.
- **One standalone chat model per import.** Models split across several files
  (`…-00001-of-00003.gguf`) can't be imported, and neither can embedding models, rerankers, or the
  vision "projector" files that sit next to some models.
- An imported model is labelled **Imported** in the model list.
- The **Import model** button only appears in the packaged desktop app.

There is still **no scan-a-folder setting**, and copying `.gguf` files into the models directory by
hand is *not* reliably picked up, because the model list is driven by a manifest rather than by
scanning the folder. Importing is what writes that manifest entry.

Also available: a model served by another program with an OpenAI-compatible API can be added as a
[connection](cloud-providers.md#an-openai-compatible-connection). The app won't install or manage that
program for you.

→ [Technical detail](for-experienced-users.md#using-ggufs-you-already-have)

---

## Using the app

### How do I stop it?
Choose **Quit XE** in the tray menu, or close the window and choose to quit. That stops the app and the AI
engine together, cleanly. If you chose **Keep running in the tray**, closing the window only hides it.

### Can I use it offline?
Yes, once the engine and a model are downloaded. Internet is only needed for downloading models,
runtimes and updates.

### It answers about my documents incorrectly, or can't find them
- Confirm the document finished processing (it's indexed after upload, not instantly).
- Very large or scanned/image-only PDFs may extract poorly — there is no OCR.
- Try more specific wording; search combines keyword and meaning-based matching.

### Can it hear me / is there voice input?
**Yes, as a separate feature.** **Preview → Transcription** turns speech into text locally with
whisper.cpp — an uploaded recording, or a live microphone or shared-screen session. The audio itself is
never stored. It is not two-way voice chat, though: reading replies aloud and transcribing speech are
two features, not a spoken conversation. → [Audio transcription](features.md#audio-transcription)

### Is Development Mode safe to try?
It runs commands (builds, tests, scripts) **as you, with your permissions**. The protections are
application-level, not an operating-system sandbox. On Windows there is no OS-level containment
underneath.

**Only point it at code you trust.** → [The full boundary](privacy-and-data.md#development-mode-and-its-limits)

---

## Data, privacy & reset

### Where is my data stored?
One folder, separate from the app:

```
%LOCALAPPDATA%\XE-Local-AI-Engine
```

Paste that into the File Explorer address bar. On Linux it is `~/.local/share/XE-Local-AI-Engine`
(or `$XDG_DATA_HOME/XE-Local-AI-Engine`). It holds your account, chats, settings, downloaded models and
the AI engine — often several GB.

### Where are the log files?
In the `logs` folder inside your data folder. **Open logs folder** in the tray menu, or on the error
screen when the app cannot start, takes you there. → [Which files to send](feedback.md#log-files)

### Does anything get sent to the internet?
Opening **Models → Installed** can contact **Hugging Face** for the catalog before you search, even
in **Offline / Manual**. Model downloads use Hugging Face. Engine components and updates use **GitHub**.
Cloud providers and web tools can send content you share with them. Read-aloud uses your browser or
operating system's speech service, which may use the network. → [Full detail](privacy-and-data.md)

### Is my data encrypted?
**Partly, and the distinction matters.** Chats, agent instructions, uploaded files and generated images
are individually encrypted. **Extracted knowledge-base text and its search index are stored
unencrypted**, because local full-text search needs to read them.

If you work with genuinely sensitive documents, use full-disk encryption (BitLocker) as well.
→ [Details](privacy-and-data.md)

### How do I completely reset the app?
1. **Stop the app** (**Quit XE** in the tray menu).
2. Delete the data folder: paste `%LOCALAPPDATA%\XE-Local-AI-Engine` into File Explorer and delete it.
3. Start the app again — it sets itself up from scratch.

This wipes your account, chats, settings **and downloaded models**. The app itself stays installed.

<details>
<summary><b>Reset your data but keep the downloaded models</b> (avoids re-downloading gigabytes)</summary>

With the app stopped, in PowerShell:

```powershell
$d = "$env:LOCALAPPDATA\XE-Local-AI-Engine"
Remove-Item -Force "$d\node.sqlite","$d\node.key"
Remove-Item -Force "$d\*.enc"
```

Deletes your account, chats and settings; keeps models and the engine.

</details>

> **Never delete `node.key` on its own.** It decrypts the sensitive fields in `node.sqlite` — removing
> it without the database makes your chats permanently unreadable. Deleting both together is fine.

### The "Create admin" button won't work during setup
The password rules are strict and the button stays disabled until **all** are satisfied:

- at least **12 characters** · an **uppercase** letter · a **lowercase** letter · a **digit** ·
  a **symbol** (e.g. `!@#$%`)

One unmet rule is almost always the reason. → [Setup walkthrough](first-run.md#step-1--create-your-local-profile)

### Do I need a real email address to sign up?
**No.** It's stored only on your machine and is never contacted, verified or transmitted — a made-up
address works. It isn't even your username: **signing in afterwards asks for the password only.**

### I forgot my password
You can set a new one **without losing anything** — your chats, models and settings all stay — as long
as you still have the **recovery code** the app showed you once at setup. There's no "forgot password"
email (there's no server to send one).

**The easy way: on the unlock page.** Start the app. On the **"Unlock this node"** page, click
**"Forgot your password? Use your recovery code"**, enter the recovery code, choose a new password and
click **"Unlock and set new password"**. The page then shows your **new recovery code** once: the code you just
used stops working, so save the new one before you continue.

**The command-line way.** First, stop the app — **Quit XE** in the tray menu. The reset won't run while
the app is still open. The recovery code goes in through the keyboard input (piped in), never as part of the
command itself, so it doesn't show up in the list of running programs.

**On Windows**

1. Open the folder you start the app from (the one containing `XE-Local-AI-Engine.exe`).
2. Click into the address bar, type `powershell`, and press **Enter** — a blue window opens.
3. Paste the line below, put in your recovery code and the new password you want, and press **Enter**. It runs the
   launcher inside `current\`, because the top-level `XE-Local-AI-Engine.exe` shows no command output:

   ```powershell
   "YOUR-RECOVERY-CODE" | & ".\current\XE-Local-AI-Engine.WindowsLauncher.exe" --reset-admin-password "YourNewPassw0rd!" --recovery-code-stdin
   ```

**On Linux**

In a terminal, in the folder you start the app from:

```bash
printf '%s\n' 'YOUR-RECOVERY-CODE' | XE_LAUNCH_MODE=desktop ./XE-Local-AI-Engine.Client --reset-admin-password 'YourNewPassw0rd!' --recovery-code-stdin
```

When it prints **`Admin password reset succeeded`** it's finished and closes on its own. Start the app
again and unlock it with the new password. Anywhere that was signed in gets signed out. **Your recovery
code changes:** the command prints the new one on a line starting `XE_RECOVERY_CODE=`, and the old code no longer
works. Save the new code now; it is not shown again.

If the command stops with *"Resetting it requires the recovery code shown at setup"* or *"The recovery
code does not unlock this node's key"* (exit code 5), the code was missing or wrong, and **nothing was
changed**. Check that you added `--recovery-code-stdin` and copied the code exactly.

> **The new password must meet the same rules as setup** — at least 12 characters with an uppercase
> letter, a lowercase letter, a digit and a symbol. If it doesn't, the command tells you and **changes
> nothing**, so your old password still works. (The reset also clears a lockout from too many wrong
> sign-in attempts.)

### I see an "Unlock this node" page
That's normal. Your data is encrypted with a key that only your admin password can open, so the app
asks for it **every time it starts** — including the restart after an update. Enter your admin password
and click **Unlock**. Until you do, the engine waits: scheduled jobs don't run and connected programs
(such as MCP clients) are turned away.

Forgot it? Use your recovery code — see [I forgot my password](#i-forgot-my-password).

An **older build** that says `node.key` is corrupt simply cannot read the protected key. Don't delete
`node.key`. → [Going back to an older version](updating.md#going-back-to-an-older-version)

### I lost my recovery code
**If you still know your password, nothing is lost.** Keep using the app, and store the password
especially carefully: the recovery code is shown only once (at setup, or on the **"Protect this node's
data"** step after upgrading an older installation), the app keeps no copy, and there is no way to show
it again or get a new one.

**If you have lost both the password and the recovery code, your data cannot be recovered** — not by
you, and not by anyone else. That is the point of the encryption: there is no back door. The only way
forward is to [start fresh](#how-do-i-completely-reset-the-app), which deletes your account, chats and
settings.

Prefer to wipe everything and start fresh instead? See
[How do I completely reset the app?](#how-do-i-completely-reset-the-app) above.

### How do I uninstall it?

**Windows:** run `current\uninstall-xe-local-ai-engine.ps1` from the folder you extracted (right-click → **Run with
PowerShell**). It stops the app, asks before deleting your data folder, and asks again if that folder holds `node.key`.
Then delete the extracted folder. → [Removing it](install-windows.md#removing-it)

**Windows, by hand:**

1. **Stop the app first** — **Quit XE** in the tray menu. Deleting files while it's running can
   corrupt the database.
2. Delete the folder you extracted.
3. Delete `%LOCALAPPDATA%\XE-Local-AI-Engine`.

**Linux:** stop the app, delete the AppImage, then delete `~/.local/share/XE-Local-AI-Engine` (or
`$XDG_DATA_HOME/XE-Local-AI-Engine` when `XDG_DATA_HOME` is set).

Nothing is written to the Windows registry or installed into Program Files.

---

## Updating

### How do I get new versions?
The app can update itself, and you can also replace it by hand. Your data folder is separate, so chats
and models carry over either way. → [Updating guide](updating.md)

### Why does it want me to sign in to GitHub?
The official updater does **not** require GitHub sign-in. It reads the public release feed anonymously. If a build
shows an updater device-login prompt, it is an old or unofficial build; replace it with a verified current release.

### Can I go back to an older version?
Yes, but **back up your data folder first:** the database upgrades automatically to newer versions and
isn't guaranteed to work with older builds.
→ [Going back to an older version](updating.md#going-back-to-an-older-version)

---

## General questions

### Is this open source? Can I see the code?
Yes. This repository **is** the source code, licensed under **Apache-2.0**. You're free to read it,
build it yourself, and redistribute it under that licence.

### Is it free? Will it stay free?
Free to use today. No pricing decisions have been made about the future.

### macOS? ARM? Linux?
**Windows and Linux, x64 only.** No macOS or ARM build exists. Linux ships as a Velopack AppImage and can update
itself by replacing that AppImage → [Linux installation](install-linux.md).

### Do I need Docker / Python / .NET?
**Docker and Python: no.**

**.NET: it depends on your platform.** The **Linux** AppImage is self-contained and needs nothing. The
**Windows** portable build is framework-dependent, so it needs the **x64 ASP.NET Core Runtime 10.0**
installed first — see [Nothing happens when I run it](#nothing-happens-when-i-run-it--the-window-flashes-and-disappears).
Everything else (the AI engine, models, the app itself) ships in the download.

### How much disk space will this really use?
- App: ~100 MB to download, ~275 MB once extracted
- Engine + starter model: ~3 GB
- A useful model: **4–20 GB each**

**5 GB gets you the starter model and nothing else.** Budget **10 GB** to run one real model, and
**30 GB+** if you want to compare a few.

### Can I run it on a server / access it from another computer?
Not supported. The app binds to `127.0.0.1` and deliberately **shuts down** if it detects a
network-reachable address. It's a local desktop application by design.

### Will it work on my machine?
If it's 64-bit Windows 10/11 with 8 GB RAM and 5 GB free disk — yes, at least on CPU. A graphics card
makes it fast rather than possible.

**Modest hardware is especially useful to test on**, so please don't count yourself out.

---

## Reporting something not covered here

→ [**How to send feedback**](feedback.md), or [open an issue](https://github.com/w0rldx/XE-Local-AI-Engine.Source/issues/new/choose).

Useful to include: what you did, what happened, your operating system, your CPU/GPU/RAM, and any error
message you saw. **"I got confused here" is a valid and valuable bug report.**

---

**[← Back to the main page](../README.md)**
