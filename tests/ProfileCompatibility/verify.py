"""Build one unchanged host against the previous SDK, then swap only SDK binaries."""
import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile

parser = argparse.ArgumentParser()
parser.add_argument("--before", required=True, type=Path)
parser.add_argument("--after", required=True, type=Path)
args = parser.parse_args()
before, after = args.before.resolve(), args.after.resolve()
project = Path(__file__).with_name("ProfileCompatibility.csproj")
with tempfile.TemporaryDirectory(prefix="mingo-profile-upgrade-") as temporary:
    output = Path(temporary)
    subprocess.run(["dotnet", "build", str(project), "-c", "Release", f"-p:HarnessBinaryRoot={before}",
                    f"-p:OutputPath={output}/", "-p:NuGetAudit=false"], check=True, timeout=60)
    for scenario in ("resume", "reject-changed"):
        folder = output / scenario
        for binaries, mode in ((before, "seed"), (after, scenario)):
            for name in ("Core", "Harness.Abstractions", "Harness"):
                shutil.copy2(binaries / f"MinGo.Agents.{name}.dll", output / f"MinGo.Agents.{name}.dll")
            subprocess.run(["dotnet", str(output / "ProfileCompatibility.dll"), mode, str(folder)], check=True, timeout=20)
