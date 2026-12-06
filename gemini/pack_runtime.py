"""Package a Windows Python 3.13 installation and the reviewed LSM profile."""
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED
import io
import sys

wheel_target = Path(sys.argv[1]).resolve()
output = Path(sys.argv[2]).resolve()
project = Path(__file__).resolve().parent
python = Path(sys.base_prefix)
if sys.platform != "win32" or sys.version_info[:2] != (3, 13):
    raise SystemExit("Build with Windows x64 Python 3.13.")
if not (wheel_target / "local_shell_mcp").is_dir():
    raise SystemExit("Install the Gemini requirements into the build directory first.")

oauth_logo = Path("local_shell_mcp/ui_static/logo.svg")
if not (wheel_target / oauth_logo).is_file():
    raise SystemExit("The OAuth authorization page requires the LSM logo asset.")

def include(relative):
    return "__pycache__" not in relative.parts and relative.suffix not in {".pyc", ".pyo"}


stdlib = io.BytesIO()
with ZipFile(stdlib, "w", ZIP_DEFLATED, compresslevel=6) as zip_file:
    for source in sorted((python / "Lib").rglob("*.py")):
        relative = source.relative_to(python / "Lib")
        if include(relative) and relative.parts[0] not in {
            "site-packages", "test", "ensurepip", "tkinter", "idlelib", "turtledemo",
        }:
            zip_file.write(source, relative.as_posix())

output.parent.mkdir(parents=True, exist_ok=True)
with ZipFile(output, "w", ZIP_DEFLATED, compresslevel=6) as zip_file:
    for name in ("python.exe", "python313.dll", "python3.dll", "vcruntime140.dll",
                 "vcruntime140_1.dll", "LICENSE.txt"):
        zip_file.write(python / name, name)
    for source in sorted((python / "DLLs").iterdir()):
        if source.suffix.lower() in {".dll", ".pyd"} and not source.name.startswith(("tk", "tcl", "_tk", "_test", "_ctypes_test")):
            zip_file.write(source, source.name)
    zip_file.writestr("python313.zip", stdlib.getvalue(), compress_type=0)
    zip_file.writestr("python313._pth", "python313.zip\n.\nLib/site-packages\nimport site\n")
    zip_file.write(project / "serve.py", "serve.py")
    zip_file.write(project / "comfy_bridge.py", "comfy_bridge.py")
    zip_file.write(project / "comfy_tools.json", "comfy_tools.json")
    zip_file.write(project / "codex_app_server.py", "codex_app_server.py")
    zip_file.write(project / "codex_bridge.py", "codex_bridge.py")
    zip_file.write(project / "codex_gemini.py", "codex_gemini.py")
    zip_file.write(project / "codex_snapshot.py", "codex_snapshot.py")
    zip_file.write(project / "codex_windows.py", "codex_windows.py")
    for source in sorted(wheel_target.rglob("*")):
        if not source.is_file():
            continue
        relative = source.relative_to(wheel_target)
        if not include(relative) or relative.parts[0] in {"bin", "share"}:
            continue
        if relative != oauth_logo and relative.parts[0] == "local_shell_mcp" and len(relative.parts) > 1 and relative.parts[1] in {
            "ui_runtime", "ui_static",
        }:
            continue
        if relative.parts[:2] == ("local_shell_mcp", "webui") and source.suffix == ".gz":
            continue
        zip_file.write(source, f"Lib/site-packages/{relative.as_posix()}")
print(output)
