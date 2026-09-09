"""Self-terminating inherited-pipe fixture; not production process containment."""
from pathlib import Path


def command(root: Path) -> str:
    root = root.resolve()
    marker = root / "descendant-finished"
    descendant = (
        "import time; from pathlib import Path; time.sleep(2); "
        + "marker=Path(" + repr(str(marker)) + "); "
        + "stage=marker.with_suffix('.ready'); stage.write_bytes(b'done'); stage.replace(marker)"
    )
    # Set cwd at launch, not inside the interpreter: a Windows venv redirector
    # is a separate process and otherwise retains the fixture directory handle.
    # Completion is an atomic marker, not evidence that the descendant exited.
    return (
        "import subprocess,sys; subprocess.Popen([sys.executable,'-B','-c',"
        + repr(descendant) + "],cwd=" + repr(str(root.parent))
        + ",stdout=sys.stdout,stderr=sys.stderr)"
    )
