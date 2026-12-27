"""Create system packages from the same verified payload as the portable edition."""
import os
import shutil
import subprocess
from pathlib import Path

APP_ID = "com.newoether.AgoraDesktop"
NAME = "agora-desktop"
URL = "https://github.com/newo-ether/AgoraDesktop"
DESCRIPTION = "Desktop chat client with local conversation history and remote sessions"


def run(*args, **kwargs):
    subprocess.run(args, check=True, **kwargs)


def layout(work: Path, app: Path):
    root = work / "system"
    for directory in ("bin", "lib", "share/applications", "share/icons/hicolor/512x512/apps", "share/licenses/agora-desktop"):
        (root / "usr" / directory).mkdir(parents=True)
    # Keep the CLI symlink relative. Do not place configuration in the package.
    shutil.copytree(app, root / "usr/lib" / NAME)
    (root / "usr/bin/agora-desktop").symlink_to("../lib/agora-desktop/AgoraDesktop")
    shutil.copyfile(app / "agora.png", root / f"usr/share/icons/hicolor/512x512/apps/{APP_ID}.png")
    shutil.copyfile(app / "Notices/LICENSE.txt", root / "usr/share/licenses/agora-desktop/LICENSE")
    desktop = root / f"usr/share/applications/{APP_ID}.desktop"
    desktop.write_text(f"""[Desktop Entry]
Type=Application
Name=Agora Desktop
Comment={DESCRIPTION}
Exec=/usr/bin/agora-desktop
Icon={APP_ID}
Terminal=false
Categories=Utility;
StartupWMClass=AgoraDesktop
""", encoding="utf-8")
    run("desktop-file-validate", desktop)
    return root


def deb(work: Path, root: Path, out: Path, version: str, arch: str):
    architecture = {"x86_64": "amd64", "aarch64": "arm64"}[arch]
    debroot = work / "deb"
    debroot.mkdir()
    shutil.copytree(root / "usr", debroot / "usr", symlinks=True, copy_function=os.link)
    control = debroot / "DEBIAN"
    control.mkdir()
    size = sum((p.stat().st_size + 1023) // 1024 for p in root.rglob("*") if p.is_file())
    (control / "control").write_text(f"""Package: {NAME}
Version: {version}-1
Section: utils
Priority: optional
Architecture: {architecture}
Maintainer: Agora Desktop contributors <newo-ether@users.noreply.github.com>
Homepage: {URL}
Installed-Size: {size}
Depends: libc6 (>= 2.34), libicu78 | libicu76 | libicu74 | libicu72, libstdc++6, zlib1g, libssl3t64 | libssl3, libx11-6, libxext6, libxrandr2, libxrender1, libsm6, libice6, libfontconfig1, libxkbcommon0, libgtk-4-1, libwebkit2gtk-4.1-0, libnotify4, libsecret-tools, libportal1, libgstreamer1.0-0, util-linux
Recommends: pulseaudio-utils, ffmpeg, xdg-utils, xdg-desktop-portal, gstreamer1.0-pipewire, gstreamer1.0-plugins-base, gstreamer1.0-plugins-good, espeak-ng, poppler-utils, gnome-keyring
Suggests: pocketsphinx, pocketsphinx-en-us, fonts-noto-cjk
Description: {DESCRIPTION}
 Self-contained .NET application for composing and managing AI conversations.
""", encoding="utf-8")
    target = out / f"{NAME}_{version}-1_{architecture}.deb"
    run("dpkg-deb", "--root-owner-group", "-Zzstd", "-z8", "--build", debroot, target)
    run("dpkg-deb", "--info", target, stdout=subprocess.DEVNULL)


def rpm(work: Path, root: Path, out: Path, version: str, arch: str):
    top = work / "rpmbuild"
    (top / "SOURCES").mkdir(parents=True)
    # The RPM build root is always separate from the publish tree. Avoid
    # post-install stripping of signed assemblies and prebuilt app hosts.
    spec = top / "agora-desktop.spec"
    spec.write_text(f"""%global debug_package %{{nil}}
%global __os_install_post %{{nil}}
Name: {NAME}
Version: {version}
Release: 1
Summary: {DESCRIPTION}
License: GPL-3.0-only
URL: {URL}
AutoReqProv: no
Requires: glibc >= 2.34, libstdc++, zlib, openssl-libs, libicu, libX11, libXext, libXrandr, libXrender, libSM, libICE, fontconfig, libxkbcommon, gtk4, webkit2gtk4.1, libnotify, libsecret, libportal, gstreamer1, util-linux
Recommends: pulseaudio-utils, ffmpeg-free, xdg-utils, xdg-desktop-portal, pipewire-gstreamer, gstreamer1-plugins-base, gstreamer1-plugins-good, espeak-ng, poppler-utils, gnome-keyring

%description
{DESCRIPTION}.

%install
mkdir -p "%{{buildroot}}"
cp -a "$AGORA_ROOT/usr" "%{{buildroot}}/"

%files
%defattr(-,root,root,-)
/usr/bin/agora-desktop
/usr/lib/agora-desktop
/usr/share/applications/{APP_ID}.desktop
/usr/share/icons/hicolor/512x512/apps/{APP_ID}.png
/usr/share/licenses/agora-desktop
""", encoding="utf-8")
    run("rpmbuild", "-bb", "--target", arch, "--define", f"_topdir {top}", "--define",
        "_binary_payload w7.zstdio", spec, env={**os.environ, "AGORA_ROOT": str(root)})
    package, = (top / "RPMS").rglob("*.rpm")
    run("rpm", "-K", package)
    shutil.copyfile(package, out / package.name)


def archlinux(work: Path, root: Path, out: Path, version: str, arch: str):
    top = work / "arch"
    top.mkdir()
    (top / "PKGBUILD").write_text(f"""pkgname={NAME}
pkgver={version}
pkgrel=1
pkgdesc='{DESCRIPTION}'
arch=('{arch}')
url='{URL}'
license=('GPL-3.0-only')
depends=('glibc>=2.34' 'gcc-libs' 'zlib' 'openssl' 'icu' 'libx11' 'libxext' 'libxrandr' 'libxrender' 'libsm' 'libice' 'fontconfig' 'libxkbcommon' 'gtk4' 'webkit2gtk-4.1' 'libnotify' 'libsecret' 'libportal' 'gstreamer' 'util-linux')
optdepends=('libpulse: microphone and playback controls' 'ffmpeg: voice and video' 'xdg-utils: opening links' 'gnome-keyring: Secret Service' 'xdg-desktop-portal: screen capture' 'gst-plugin-pipewire: Wayland video' 'gst-plugins-base: video' 'gst-plugins-good: video' 'espeak-ng: speech' 'poppler: PDF' 'noto-fonts-cjk: CJK text')
options=('!strip' '!debug' '!emptydirs' '!purge' '!lto')
package() {{
    cp -a "$startdir/../system/usr" "$pkgdir/"
}}
""", encoding="utf-8")
    config = top / "makepkg.conf"
    config.write_text(f"""source /etc/makepkg.conf
CARCH={arch}
PKGEXT='.pkg.tar.zst'
COMPRESSZST=(zstd -c -z -q -8 -)
""", encoding="utf-8")
    run("makepkg", "--config", config, "--nodeps", "--noconfirm", "--nosign", "--nocolor",
        cwd=top, env={**os.environ, "PKGDEST": str(top), "PKGEXT": ".pkg.tar.zst"})
    package, = top.glob("*.pkg.tar.zst")
    run("bsdtar", "-xOf", package, ".PKGINFO", stdout=subprocess.DEVNULL)
    shutil.copyfile(package, out / package.name)
