"""Build and verify the managed Linux desktop, user installer and distro packages."""
import argparse
import hashlib
import os
from pathlib import Path
import platform
import re
import shutil
import stat
import subprocess
import tempfile
import xml.etree.ElementTree as ET

import distro
import notices

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
PROJECT = ROOT / "AgoraDesktop/AgoraDesktop.csproj"
ARCH = {"linux-x64": ("x86_64", "amd64", 62), "linux-arm64": ("aarch64", "arm64", 183)}
HELPERS = ("agora-controls", "agora-screencast", "agora-preview")
TARGETS = ("portable", "setup", "deb", "rpm", "arch")
MANIFEST = "AgoraDesktop.files"


def sha(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def check_elf(path, rid):
    with path.open("rb") as stream:
        head = stream.read(20)
    if head[:6] != b"\x7fELF\x02\x01" or int.from_bytes(head[18:20], "little") != ARCH[rid][2]:
        raise ValueError(f"Wrong architecture or invalid executable for {rid}: {path.name}")


def read_bundle(args):
    if not args.filo_dir and not args.filo_sha256:
        return []
    if not args.filo_dir or not re.fullmatch("[0-9a-fA-F]{64}", args.filo_sha256 or ""):
        raise ValueError("Supply both --filo-dir and a trusted --filo-sha256 for the selected CPU.")
    filename = f"filo-linux-{ARCH[args.rid][1]}"
    checks = (args.filo_dir / "checksums-linux.txt").read_text().splitlines()
    for name in (filename, "LICENSE", "THIRD_PARTY_NOTICES.txt"):
        file = args.filo_dir / name
        if file.is_symlink() or not file.is_file() or f"{sha(file)}  {name}" not in checks:
            raise ValueError(f"Invalid Filo release asset: {name}")
    binary = args.filo_dir / filename
    if sha(binary) != args.filo_sha256.lower():
        raise ValueError("Filo checksum mismatch")
    check_elf(binary, args.rid)
    return ["-p:FiloLinuxBundle=" + str(binary.resolve())]


def publish(args, work, version):
    props = read_bundle(args)
    native = args.native_dir or work / "native"
    if args.native_dir is None:
        if platform.machine() != ARCH[args.rid][0]:
            raise ValueError("Cross-packaging needs --native-dir containing the target's prebuilt GTK helpers.")
        distro.run("sh", PROJECT.parent / "Platform/Linux/Native/build.sh", native)
    for helper in HELPERS:
        check_elf(native / helper, args.rid)
    if not args.skip_tests:
        distro.run("dotnet", "build", "AgoraDesktop.slnx", "-c", "Release", cwd=ROOT)
        distro.run("dotnet", "test", "Agora.Runtime.Tests/Agora.Runtime.Tests.csproj",
                   "-c", "Release", "--no-build", cwd=ROOT)
    app = work / distro.NAME
    artifacts = work / "build"
    distro.run("dotnet", "publish", PROJECT, "-r", args.rid, "-c", "Release", "--self-contained", "true",
               "--artifacts-path", artifacts, "-o", app, "-p:AgoraPackagePlatform=Linux", "-p:DebugType=None",
               "-p:DebugSymbols=false", "-p:PrebuiltLinuxNative=true", "-p:LinuxNativeDir=" + str(native.resolve()),
               *props, cwd=ROOT)
    for file in app.rglob("*.pdb"):
        file.unlink()
    for name in ("System.Speech.dll", "NAudio.WinMM.dll", "Microsoft.Web.WebView2.Core.dll"):
        if (app / name).exists():
            raise ValueError(f"Unexpected Windows payload: {name}")
    for name in ("AgoraDesktop", *HELPERS, "libcoreclr.so", "libe_sqlite3.so", "libSkiaSharp.so"):
        check_elf(app / name, args.rid)
    for name in HELPERS:
        if sha(native / name) != sha(app / name):
            raise ValueError(f"Native helper changed: {name}")
    shutil.copyfile(PROJECT.parent / "Assets/agora.png", app / "agora.png")
    notices.collect(ROOT, app, artifacts / "obj/AgoraDesktop/project.assets.json", version, args.filo_dir)
    for file in app.rglob("*"):
        if file.is_symlink():
            raise ValueError(f"Unexpected link: {file}")
        file.chmod(0o755 if file.is_dir() or file.name in (*HELPERS, "AgoraDesktop") else 0o644)
    app.chmod(0o755)
    (app / MANIFEST).write_bytes(inventory(app))
    return app


def inventory(folder):
    entries = []
    for f in sorted(folder.rglob("*")):
        if f.is_symlink():
            raise ValueError(f"Unexpected link: {f}")
        if f.is_file() and f != folder / MANIFEST:
            entries.append(f"{sha(f)}  {f.relative_to(folder).as_posix()}\n")
    return "".join(entries).encode()


def portable(app, out, stem, targets, machine):
    archive = out / f"{stem}.tar.gz"
    distro.run("tar", "--sort=name", "--owner=0", "--group=0", "--numeric-owner",
               "--use-compress-program=gzip -9n", "-cf", archive, "-C", app.parent, app.name)
    if "setup" in targets:
        setup = out / f"{stem}-Setup.run"
        head = (HERE / "setup.in").read_text()
        head = head.replace("@SIZE@", str(archive.stat().st_size)).replace("@SHA@", sha(archive))
        with setup.open("xb") as file, archive.open("rb") as payload:
            file.write(head.replace("@MACHINE@", machine).encode())
            shutil.copyfileobj(payload, file)
        setup.chmod(0o755)
        with setup.open("rb") as file, archive.open("rb") as payload:
            file.seek(-archive.stat().st_size, os.SEEK_END)
            while block := payload.read(1 << 20):
                if block != file.read(len(block)):
                    raise ValueError("Installer payload mismatch")
    if "portable" not in targets:
        archive.unlink()


def verify(target, app):
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        if target.name.endswith(".run"):
            # Compare the embedded archive above. Never execute installers on the build host.
            return
        if target.name.endswith(".deb"):
            distro.run("dpkg-deb", "--extract", target, root)
        else:
            distro.run("bsdtar", "-xf", target, "-C", root)
        if target.name.endswith(".tar.gz"):
            recovered = root / app.name
        else:
            recovered = root / "usr/lib/agora-desktop"
            if os.readlink(root / "usr/bin/agora-desktop") != "../lib/agora-desktop/AgoraDesktop":
                raise ValueError("Unexpected system launcher")
            distro.run("desktop-file-validate", root / f"usr/share/applications/{distro.APP_ID}.desktop")
        expected = (app / MANIFEST).read_bytes()
        if inventory(recovered) != expected or (recovered / MANIFEST).read_bytes() != expected:
            raise ValueError(f"Archive changed the payload: {target.name}")
        for name in ("AgoraDesktop", *HELPERS):
            if not (recovered / name).stat().st_mode & stat.S_IXUSR:
                raise ValueError(f"Executable bit missing: {name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New directory for one architecture")
    parser.add_argument("--rid", choices=ARCH, default=next((k for k, v in ARCH.items() if v[0] == platform.machine()), None))
    parser.add_argument("--native-dir", type=Path)
    parser.add_argument("--filo-dir", type=Path)
    parser.add_argument("--filo-sha256")
    parser.add_argument("--targets", nargs="+", choices=TARGETS, default=list(TARGETS))
    parser.add_argument("--skip-tests", action="store_true", help="Use after a separate build and test gate")
    args = parser.parse_args()
    if platform.system() != "Linux" or not args.rid or os.geteuid() == 0:
        parser.error("Build on Linux as a regular user and select a supported --rid.")
    version, = [node.text.strip() for node in ET.parse(PROJECT).findall("PropertyGroup/Version")]
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("Invalid application version")
    if args.output.is_symlink() or args.output.exists():
        parser.error("Output must be a new directory.")
    out = args.output.absolute()
    os.umask(0o022)
    targets = set(args.targets)
    machine = ARCH[args.rid][0]
    with tempfile.TemporaryDirectory(prefix="agora-package-") as tmp:
        work = Path(tmp)
        app = publish(args, work, version)
        assets = work / "packages"
        assets.mkdir()
        if targets & {"setup", "portable"}:
            portable(app, assets, f"AgoraDesktop-v{version}-{args.rid}", targets, machine)
        packagers = {"deb": distro.deb, "rpm": distro.rpm, "arch": distro.archlinux}
        if system := targets.intersection(packagers):
            layout = distro.layout(work, app)
            for kind in sorted(system):
                packagers[kind](work, layout, assets, version, machine)
        products = sorted(assets.iterdir())
        if len(products) != len(targets):
            raise ValueError("Missing or duplicate package")
        for target in products:
            verify(target, app)
        checks = f"SHA256SUMS-{args.rid}.txt"
        (assets / checks).write_text("".join(f"{sha(p)}  {p.name}\n" for p in products))
        out.parent.mkdir(exist_ok=True, parents=True)
        shutil.copytree(assets, out)
        distro.run("sha256sum", "--check", checks, cwd=out)
        print(f"Packages: {out}")


if __name__ == "__main__":
    main()
