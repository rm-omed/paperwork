"""Stage the x64 Python runtime and Paperwork's processing libraries."""

import platform
import shutil
import sys
from importlib.metadata import distribution
from pathlib import Path


DISTRIBUTIONS = (
    "Pillow", "numpy", "pypdf", "pypdfium2", "reportlab", "charset-normalizer",
    "cryptography", "cffi", "pycparser",
    "pdfplumber", "pdfminer.six", "python-docx", "lxml", "typing-extensions",
)


def ignore_library_files(directory, entries):
    ignored = {"__pycache__", "site-packages", "idlelib", "test", "tkinter", "turtledemo", "ensurepip"}
    return ignored.intersection(entries)


def stage_distribution(name, target):
    package = distribution(name)
    root = Path(package.locate_file("")).resolve()
    if package.files is None:
        raise ValueError(f"{name} is missing its installation records. Reinstall it from a wheel.")
    count = 0
    for record in package.files:
        source = Path(package.locate_file(record)).resolve()
        if not source.is_relative_to(root) or not source.is_file():
            continue
        relative = source.relative_to(root)
        if source.suffix in {".pyc", ".pth"} or "__pycache__" in relative.parts:
            continue
        output = target / relative
        output.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(source, output)
        count += 1
    if count == 0:
        raise ValueError(f"No package files were found for {name}.")
    return f"{name} {package.version}"


def main():
    target = Path(sys.argv[1]).resolve()
    if (
        sys.platform != "win32" or platform.machine().upper() != "AMD64"
        or sys.maxsize < 2**32 or sys.version_info < (3, 12)
    ):
        raise ValueError("Build the installer using x64 CPython 3.12 or newer on Windows.")
    source = Path(sys.base_prefix)
    target.mkdir(parents=True)
    for filename in ("python.exe", "python3.dll", f"python{sys.version_info.major}{sys.version_info.minor}.dll", "LICENSE.txt"):
        shutil.copy2(source / filename, target / filename)
    for runtime_dll in source.glob("vcruntime*.dll"):
        shutil.copy2(runtime_dll, target / runtime_dll.name)
    shutil.copytree(source / "Lib", target / "Lib", ignore=ignore_library_files)
    shutil.copytree(
        source / "DLLs",
        target / "DLLs",
        ignore=shutil.ignore_patterns("_test*", "_ctypes_test*", "_tkinter*", "tcl*.dll", "tk*.dll"),
    )
    packages = target / "Lib" / "site-packages"
    packages.mkdir()
    versions = [stage_distribution(name, packages) for name in DISTRIBUTIONS]
    (target / "python._pth").write_text(
        "Lib\nDLLs\nLib\\site-packages\n..\\..\\engine\n", encoding="ascii"
    )
    inventory = [f"Python {platform.python_version()}", *versions]
    (target / "PackageVersions.txt").write_text("\n".join(inventory) + "\n", encoding="utf-8")
    print(", ".join(inventory))


if __name__ == "__main__":
    main()
