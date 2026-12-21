"""Launch the audited GNM worker using only the admitted Python package directory."""

from pathlib import Path
import runpy
import sys


def deny_egress(event, _args):
    if event.startswith("socket.") or event in {"subprocess.Popen", "os.system", "os.exec", "os.spawn", "os.posix_spawn"}:
        raise PermissionError("GNM worker network access and child execution are disabled.")


def main(args):
    if len(args) != 7 or not sys.flags.isolated or not sys.flags.no_site or not sys.dont_write_bytecode:
        raise ValueError("The GNM launcher requires isolated, cache-only Python startup flags.")
    version, home, packages, worker, *arguments = args
    if version != ".".join(str(value) for value in sys.version_info[:3]):
        raise ValueError("The GNM launcher Python version differs from its exact registration.")
    python_home = Path(home).resolve(strict=True)
    if (Path(sys.base_prefix).resolve(strict=True) != python_home
            or any(not item or not Path(item).resolve().is_relative_to(python_home) for item in sys.path)):
        raise ValueError("Python resolved an interpreter library outside the admitted installation.")
    package_dir, worker_file = Path(packages), Path(worker)
    if not package_dir.is_absolute() or not package_dir.is_dir() or not worker_file.is_absolute() or not worker_file.is_file():
        raise ValueError("The GNM launcher needs the admitted package and audited worker locations.")
    sys.addaudithook(deny_egress)
    sys.path.append(str(package_dir))
    sys.argv = [str(worker_file), *arguments]
    return runpy.run_path(str(worker_file), run_name="__main__")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except Exception as exc:
        print(f"GNM startup failed: {type(exc).__name__}", file=sys.stderr)
        raise SystemExit(1) from None
