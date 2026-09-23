"""Self-terminating inherited-pipe fixture; not production process containment."""
from pathlib import Path


def command(root: Path, *, completion_delay_seconds: int = 3) -> str:
    if type(completion_delay_seconds) is not int or not 1 <= completion_delay_seconds <= 30:
        raise ValueError("completion delay must be an integer from 1 through 30 seconds")
    root = root.resolve()
    started = root / "descendant-started"
    marker = root / "descendant-finished"
    descendant = (
        "import time; from pathlib import Path; "
        + "started=Path(" + repr(str(started)) + "); "
        + "started_stage=started.with_suffix('.ready'); "
        + "started_stage.write_bytes(b'started'); started_stage.replace(started); "
        + f"time.sleep({completion_delay_seconds}); marker=Path(" + repr(str(marker)) + "); "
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
