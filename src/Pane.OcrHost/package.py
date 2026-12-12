"""使用固定发行归档制包。清单仅在明确指定 --freeze 时写入产品源码。"""
import argparse
import hashlib
import json
import subprocess
import urllib.request
import zipfile
from pathlib import Path

VERSION = "2026.12.1"
ROOT = Path(__file__).resolve().parents[2]
INPUTS = {
    "ort.nupkg": "25fe172f7fcdf34f2b5b02c8b997f6b88abc282956849d4af4335af23d0c4e4a",
    "rapidocr.whl": "2fc34e26cd0f48514804a94f8832283039c7334076bff60768b1fed9ad068050",
}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def archive(out, family, members):
    members["SHA256SUMS.txt"] = "".join(
        f"{digest(data)}  {name}\n" for name, data in sorted(members.items())
    ).encode()
    name = f"{family}-{VERSION}.zip"
    with zipfile.ZipFile(out / name, "w") as package:
        for key, data in sorted(members.items()):
            entry = zipfile.ZipInfo(key, (2026, 1, 1, 0, 0, 0))
            entry.create_system = 0
            package.writestr(entry, data, zipfile.ZIP_DEFLATED, 6)
    data = (out / name).read_bytes()
    return dict(name=name, length=len(data), hash=digest(data),
                expanded=sum(map(len, members.values())),
                urls=[f"https://github.com/LBEILC/Pane/releases/download/ocr-{VERSION}/{name}",
                      f"https://pane.lubeiluchen.com/downloads/ocr/{VERSION}/{name}"],
                files=[dict(name=k, length=len(v), hash=digest(v)) for k, v in sorted(members.items())])


def main():
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("inputs", type=Path)
    args.add_argument("output", type=Path)
    args.add_argument("--freeze", action="store_true")
    args.add_argument("--fetch", action="store_true", help="缺少输入归档时从固定上游下载并核对 SHA-256")
    options = args.parse_args()
    for name, expected in INPUTS.items():
        path = options.inputs / name
        if options.fetch and not path.exists():
            options.inputs.mkdir(parents=True, exist_ok=True)
            if name == "ort.nupkg":
                url = ("https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/1.23.2/"
                       "microsoft.ml.onnxruntime.1.23.2.nupkg")
            else:
                with urllib.request.urlopen("https://pypi.org/pypi/rapidocr/3.10.0/json", timeout=30) as response:
                    url = next(u["url"] for u in json.load(response)["urls"] if u["digests"]["sha256"] == expected)
            with urllib.request.urlopen(url, timeout=120) as response:
                raw = response.read(125_000_000)
            if digest(raw) != expected:
                raise ValueError(name)
            path.write_bytes(raw)
        if digest(path.read_bytes()) != expected:
            raise ValueError(name)
    out = options.output.resolve()
    out.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(options.inputs / "ort.nupkg") as ort:
        engine = {name: ort.read("runtimes/win-x64/native/" + name)
                  for name in ("onnxruntime.dll", "onnxruntime_providers_shared.dll")}
        engine["ORT-LICENSE.txt"] = ort.read("LICENSE")
        engine["ThirdPartyNotices.txt"] = ort.read("ThirdPartyNotices.txt")
        include = out / "include"
        include.mkdir(exist_ok=True)
        for key in ort.namelist():
            if key.startswith("build/native/include/") and key.endswith(".h"):
                (include / Path(key).name).write_bytes(ort.read(key))
        hashes = bytes.fromhex(digest(engine["onnxruntime.dll"]))
        (include / "runtime_hash.h").write_text("constexpr unsigned char runtimeHash[] = {" +
            ",".join(map(str, hashes)) + "};\n", encoding="ascii")
    host = out / "Pane.OcrHost.exe"
    subprocess.run(["cl.exe", "/nologo", "/utf-8", "/O2", "/MT", "/EHsc", "/std:c++20",
                    "/DNOMINMAX", "/Brepro", f"/I{include}", str(ROOT / "src/Pane.OcrHost/main.cpp"),
                    f"/Fo{out / 'main.obj'}", "/link", "/Brepro", f"/OUT:{host}", "bcrypt.lib",
                    "wer.lib"], cwd=out, check=True)
    engine[host.name] = host.read_bytes()
    # 本地源码可能按 LF 或 CRLF 检出。发行物内的项目许可统一使用 Windows 行尾。
    for member, source in (("Pane-LICENSE.txt", "LICENSE"), ("Pane-EXCEPTION.md", "LICENSE-EXCEPTION.md")):
        engine[member] = (ROOT / source).read_bytes().replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
    with zipfile.ZipFile(options.inputs / "rapidocr.whl") as wheel:
        models = {Path(k).name: wheel.read(k) for k in wheel.namelist()
                  if k.startswith("rapidocr/models/") and k.endswith(".onnx")}
        prefix = "rapidocr-3.10.0.dist-info/licenses/"
        models["Apache-2.0.txt"] = wheel.read(prefix + "LICENSE")
        models["MODEL_LICENSES.md"] = wheel.read(prefix + "MODEL_LICENSES.md")
    catalog = dict(version=VERSION, abi=1, architecture="x64", minimumPane="1.4.1",
                   engine=archive(out, "engine-win-x64", engine), models=archive(out, "models-cjk", models))
    data = (json.dumps(catalog, indent=2) + "\n").encode()
    (out / "catalog.json").write_bytes(data)
    if options.freeze:
        path = ROOT / "src/Pane.App/Services/Ocr/catalog.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(data)


if __name__ == "__main__":
    main()
