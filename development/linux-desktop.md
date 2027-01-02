# Desktop platforms and Linux packaging

## Instruction Directories

On Linux the selected app data directory is the first protected directory.
Its parent path may contain system aliases such as Fedora Atomic's
`/home` pointing to `/var/home`. Check the data directory itself, each store
directory, Markdown entries and metadata for links on every access. Preserve
the Windows reparse-point policy. A blocked instruction read fails the pass
locally with `instruction_storage` before contacting the provider. Exercise
the first request and the saved memory case with `InstructionLinkTests`.

## Choose an installation

Use one installation method per account. Close the program with **Quit** before upgrading. On a desktop without a tray host, launch it again to show the existing window.

| Method | Program location | Update and remove |
| --- | --- | --- |
| User installer | Choose an absolute path in Setup. The default is `~/.local/opt/agora-desktop`. | Rerun Setup for the registered directory. Use the launcher's **Uninstall** action or the installer with `--uninstall`. |
| Distribution package | `/usr/lib/agora-desktop`, with `/usr/bin/agora-desktop` and a system launcher | Use APT, DNF or pacman to update or remove `agora-desktop`. |
| Portable | Extract the complete `.tar.gz` archive where your account can run binaries. | Unpack into a new directory. Remove the old program directory after quitting. |

The user installer runs without root. It verifies the archive and files, registers a per-user launcher and checks ownership of an existing installation before replacing or removing it. If a folder contains other files or a launcher has been edited, keep a copy of the changes and review the diagnostic. Use a fresh empty folder for a first installation. To move a registered installation, uninstall the program and choose the new directory in Setup.

```sh
# Run in a directory with a single verified installer for this machine.
sh ./AgoraDesktop-*-Setup.run
# For unattended setup or removal, choose the applicable command.
sh ./AgoraDesktop-*-Setup.run --prefix "$HOME/Apps/Agora Desktop" --yes
sh ./AgoraDesktop-*-Setup.run --uninstall --yes
```

The database, archives and provider settings live outside the application folder. Desktop stores its profile under `$XDG_DATA_HOME/AgoraDesktop`, normally `~/.local/share/AgoraDesktop`. User setup keeps that profile, its Secret Service credentials and Filo's independent installation. The Windows installer also offers a folder on first installation and reuses it for upgrades. The folder choice applies to Desktop only.

## Runtime

Use a glibc desktop with X11 or XWayland, a session bus, a private `XDG_RUNTIME_DIR` and an unlocked Secret Service collection. The Linux packages carry .NET. Install the desktop libraries listed in [distro.py](../packaging/linux/distro.py) on the target system, including for portable and user installs. For Debian 13 with a working desktop, this covers the additional features.

```sh
sudo apt install libgtk-4-1 libwebkit2gtk-4.1-0 libportal1 libnotify4 libsecret-tools gnome-keyring \
  util-linux xdg-utils xdg-desktop-portal gstreamer1.0-pipewire gstreamer1.0-plugins-base \
  gstreamer1.0-plugins-good pulseaudio-utils ffmpeg poppler-utils espeak-ng fonts-noto-cjk
```

| Feature | Linux behavior and dependencies |
| --- | --- |
| Frame and tray | One client-drawn title area with minimize, maximize and close on the right. Use managed buttons on Wayland, including XWayland windows reporting an XID. Only X11 may overlay GTK4 controls. Keep the managed buttons when the helper is unavailable. The tray uses StatusNotifierItem. Desktop notifications use libnotify. |
| Preview | WebKitGTK 4.1 renders interactive HTML in its own process. GTK3 and GTK4 stay in separate helpers. |
| Speech and media | PulseAudio or PipeWire with Pulse compatibility and `pactl`, `parec` and `pacat`. Use eSpeak NG for local reading, PocketSphinx with a matching acoustic model for local dictation, or configure provider speech. FFmpeg supplies audio/video conversion and camera capture. PDF uses Poppler. |
| Screen sharing | On Wayland, install a portal backend for your compositor, PipeWire and the GStreamer PipeWire plugin. Select a source in the system prompt. The frame and embedded previews still need XWayland. |
| Keys and sync | `secret-tool` accesses Secret Service. Unlock the keyring in the desktop session if credentials are unavailable. The app never falls back to storing provider secrets in a plain settings file. |
| Local Shell | Off by default. Commands run as the signed-in user under Bash. Each foreground job has its own process group. Turning off a device removes it from tool discovery and prevents new calls to it. |

## Remote

Use **Settings → Remote** to select clients and manage Filo. On Linux this is a per-user installation, managed from the same graphical login. The manager checks the receipt and binary, previews the selection, and applies a change only if the installed revision and client list still match. An uninstall from Desktop keeps the pairing settings. Use the [Filo verification matrix](https://github.com/newo-ether/filo/blob/main/docs/linux-remote-verification.md) for the native requirements and the evidence per client.

Agora Desktop serves existing conversations directly from its running owner. Keep these behaviors when extending the protocol.

- The [Filo session list](README.md#filo-remote-session-acceptance-2026-12-26) filters blank, ID-only and localized New Chat titles before paging. Named sessions need visible content or an active run with recorded progress. Local drafts, direct lookups and subagent navigation stay available.
- New Chat can preview the model's token budget and the selected prompt without creating a chat, sending a model request or persisting edits. Only prompt IDs and titles are exposed in the picker. A stale selection must be replaceable.
- Preview and first send use the same native overrides. System prompt inheritance, tool permissions and the selected branch belong to the native runtime.
- Allow the existing single-message actions. Keep permanent deletion of a whole conversation outside the Remote surface.

## Build

Use the .NET 10 SDK, Python 3.11 or later, a C compiler, pkg-config and development headers for GTK4, X11, WebKitGTK 4.1, libportal and GStreamer. The full packaging command also needs GNU tar, gzip, SHA-256 tools, desktop-file-utils, bsdtar, dpkg-deb, rpmbuild, makepkg, fakeroot and zstd. On Debian 13 install the build tools in addition to the SDK.

```sh
sudo apt install build-essential pkg-config libgtk-4-dev libx11-dev libwebkit2gtk-4.1-dev \
  libportal-dev libgstreamer1.0-dev python3 desktop-file-utils libarchive-tools dpkg-dev \
  rpm makepkg fakeroot zstd
dotnet build AgoraDesktop.slnx -c Release
dotnet test Agora.Runtime.Tests/Agora.Runtime.Tests.csproj -c Release --no-build
sh build-linux.sh "$PWD/artifacts/linux-x64" --rid linux-x64
```

Build as an ordinary user. The output directory must be new. The portable archive and the user installer share one `gzip -9n` tar payload. This changes build time and compressed size only. Extraction needs the same gzip support as before. Distribution packages keep their own compression settings. The packager verifies the helper architecture, unpacks each requested artifact, checks the payload and emits `SHA256SUMS-<rid>.txt`. Restrict targets with `--targets setup portable` or any subset of `setup portable deb rpm arch`. Use `--skip-tests` after a separate test pass.

For portable binaries across distributions, compile the native helpers on the oldest supported userspace for the CPU. Example for an ARM64 build host or matching build container, followed by packaging on a Linux host with the target runtime packs available.

```sh
sh AgoraDesktop/Platform/Linux/Native/build.sh /tmp/agora-native-arm64
# Copy that directory to the packaging host if necessary.
sh build-linux.sh "$PWD/artifacts/linux-arm64" --rid linux-arm64 --native-dir /tmp/agora-native-arm64
```

To include an offline Filo installer, supply `--filo-dir` with the official binary, `checksums-linux.txt`, `LICENSE` and `THIRD_PARTY_NOTICES.txt`. Pin the selected binary's digest with `--filo-sha256`. Windows uses `-FiloBundle` and `-FiloBundleSha256` for its ZIP. Installing Desktop leaves Filo installation under the user's control.

Windows `build.ps1` verifies the pinned release ZIP before packing. Its SDK-only
[packing tool](../packaging/windows/FiloPack.csproj) verifies the managed manifest,
then stores the same entries in one Brotli-compressed ZIP resource instead of
compressing each executable separately. The original ZIP remains the fallback
if the stored ZIP would exceed 128 MiB or packing would not save space. Only the
private embedded representation changes. The public download, Linux binary and
unbundled build stay unchanged. No code runs from the archive during packaging.
The Windows driver expands the resource only for offline Filo management, checks
its length and digest, and applies the normal ZIP, manifest and file checks.
A broken resource fails closed. The verified staging ZIP gets its own digest for
the elevated handoff. Packaging must round-trip the chosen representation and
check the published assembly against the pinned input before building Setup,
ZIP and 7z. To roll back, pass the verified ZIP as the original MSBuild
`FiloBundle` property instead of `FiloPackedBundle`.

## Platform boundary

### Platform source selection

Check both `AgoraPackagePlatform` values in separate artifact directories.
Verify the application, execution and storage assemblies against their portable
PDBs. Each platform directory contributes its own source documents and types.
Windows selects WebView2, System.Speech, NAudio.WinMM and ProtectedData. Check
that Linux excludes these references. NuGet dependencies can still carry
multiple runtime identifiers in the intermediate directory. Inspect the actual
RID package and run native host tests before claiming installer or service
coverage.

Keep platform selection in the factories. The development build compiles both families, so tests can detect drift. Packagers set `AgoraPackagePlatform` to `Linux` or `Windows`. [Directory.Build.targets](../Directory.Build.targets) removes the other family's source and the project files select the matching libraries and resources.

- [DesktopPlatform](../AgoraDesktop/Platform/) owns frame controls, tray, notifications, setup, audio, camera and HTML hosts. The Avalonia chat UI and commands are shared.
- [ExecutionPlatform](../Agora.Execution/Platform/) owns process groups, key storage, local shell, filesystem checks, IPC and the Filo driver. Shared Filo code owns the operation plan, version policy and verified release download.
- [Storage](../Agora.Storage/Platform/) supplies host path semantics. Runtime reducers keep the same command and lifecycle rules on both platforms.

## Verification

Run the real UI suite on a graphical test desktop with a window manager, media tools, a working audio device or loopback sink and the required session services. Run installer checks under a disposable desktop account with Xvfb, xauth, D-Bus and xdotool.

```sh
dotnet run --project AgoraDesktop.UiTests/AgoraDesktop.UiTests.csproj -c Release --no-build
sh packaging/linux/test-setup.sh /absolute/path/to/AgoraDesktop-Setup.run --ui
```

For a paired Android test, first build the desktop in Release and compile the Android test classes. Run the following in the Android checkout with its SDK installed. Keep port 39453 free. The [Linux test launcher](verify-peer-sync-linux.sh) creates an isolated D-Bus session, keyring, user profile and invitation. It requires the final exchange marker. Windows has an [equivalent runner](verify-peer-sync.ps1).

```sh
sh gradlew :app:compileFdroidDebugUnitTestKotlin
bash ../AgoraDesktop/development/verify-peer-sync-linux.sh \
  sh gradlew --offline :app:testFdroidDebugUnitTest --tests '*PeerInteropTest' --rerun
```

### Verified configurations

| Environment | Exercise |
| --- | --- |
| Windows x64 and Debian 13 x64 | Runtime and interactive UI suites, native key storage, Filo management, Remote prompt preview and Android JVM pairing with branch replay, 128 MiB of history and incremental changes |
| Debian 13 XFCE | Install using the per-user launcher, move, resize on eight edges and corners, maximize, restore, minimize, hide to tray, and reopen the same instance |
| Sway with XWayland and a portal | Interactive screen selection and changing captured frames |
| Debian 13, Ubuntu 24.04, Arch and Fedora 45 x64 | Isolated distribution installations, payload verification, reinstall, frameless window checks with a window manager, single instance and removal |
| Debian 13, Arch Linux ARM and Fedora 45 ARM64 under QEMU | Install and reinstall the DEB, Arch package and RPM in isolated distribution containers. Verify the payload, window controls and single instance, then uninstall. |
| Linux x64 and emulated ARM64 | Exercise the per-user installer on a custom path, repeat the installation, reject unexpected files and links, uninstall, and launch the portable archive from a path with spaces. |

Package tests ran without network access in preconfigured environments. Physical ARM64 devices, standalone Wayland without XWayland, physical camera quality and each vendor's tray implementation require separate qualification.
