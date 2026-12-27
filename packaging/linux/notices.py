"""Collect notices for the actual self-contained release, including the runtime."""
import json
import shutil
import xml.etree.ElementTree as ET
from pathlib import Path


def collect(root: Path, app: Path, assets_file: Path, version: str, filo: Path | None):
    notices = app / "Notices"
    notices.mkdir()
    shutil.copyfile(root / "LICENSE", notices / "LICENSE.txt")
    shutil.copy(root / "Agora.Execution/Generation/Tokens/O200k.LICENSE.txt", notices)
    notice = (root / "NOTICE.md").read_text(encoding="utf-8-sig")
    (notices / "Agora.md").write_text(notice.replace("AgoraDesktop/Assets/", "../Assets/")
                                    .replace("Agora.Execution/Generation/Tokens/", ""), encoding="utf-8")
    web = root / "Agora.Execution/WebUi/Assets"
    for file in web.rglob("*LICENSE"):
        target = notices / "WebUI" / file.relative_to(web)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(file, target)
    if filo:
        (notices / "Filo").mkdir()
        for name in ("LICENSE", "THIRD_PARTY_NOTICES.txt"):
            shutil.copyfile(filo / name, notices / "Filo" / name)
    lines = [f"Agora Desktop v{version}", "https://github.com/newo-ether/AgoraDesktop", "",
             "See Agora.md for fonts and asset credits.", ""]
    search = json.loads(assets_file.read_bytes())["packageFolders"]
    deps = json.loads((app / "AgoraDesktop.deps.json").read_bytes())["libraries"]
    for library, item in sorted(deps.items()):
        if item["type"] == "project":
            continue
        package = library.removeprefix("runtimepack.")
        folder = next((Path(p) / package.lower() for p in search if (Path(p) / package.lower()).is_dir()), None)
        if folder is None:
            raise ValueError(f"No NuGet metadata for {package}")
        meta = ET.parse(next(folder.glob("*.nuspec"))).getroot().find("{*}metadata")
        license_id = meta.findtext("{*}license")
        credit = meta.findtext("{*}copyright") or meta.findtext("{*}authors")
        if not license_id or not credit:
            raise ValueError(f"Missing attribution for {package}")
        lines += [f"{package}  {license_id}", credit, f"https://www.nuget.org/packages/{package}", ""]
        for file in folder.iterdir():
            if file.is_file() and file.name.lower().startswith(("license", "third-party-notices", "copyright",
                                                                "copying", "notice")):
                shutil.copyfile(file, notices / f"{package.replace('/', '-')}-{file.name}")
        if package.startswith("Microsoft.NETCore.App.Runtime."):
            mit = (folder / "LICENSE.TXT").read_text(encoding="utf-8-sig")
            lines += ["Terms for MIT-licensed packages", mit[mit.index("Permission is hereby granted"):], ""]
        name = package.split("/")[0]
        if name in {"Markdig", "QRCoder"}:
            shutil.copy(root / f"packaging/windows/notices/{name}.txt", notices)
    (notices / "Dependencies.txt").write_text("\n".join(lines), encoding="utf-8")
