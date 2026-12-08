"""Which main-thread-only Unity APIs can the simulation reach? (the engine's thread audit, on this game)

    python Tools/thread_audit.py [--all]

Reads the assemblies Unity last compiled (Library/ScriptAssemblies), so compile in Unity first. Walks every call
reachable from the time manager's hour and lists each one that ends in a Unity call that only works on the main
thread, with the chain leading to it. A finding is fixed by posting the presentation call
(Core.Systems.SimulationThread.PostToMain) or by taking the Unity call out of the simulation's path. The tool and
what it can and cannot see: Assets/Archon-Engine/Tools~/thread-audit/Program.cs.
"""
import glob
import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TOOL = ROOT / "Assets" / "Archon-Engine" / "Tools~" / "thread-audit"
FIRST_PARTY = "Assembly-CSharp,Core,Engine,MapAssembly,Scripting,Utils,StarterKit,Network"
ENTRIES = ["Core.Systems.TimeManager::AdvanceHour"]
# Reached only on paths the simulation thread does not take (each checks the thread first), or not part of this game
IGNORE = [
    "FileLogger::get_Instance",       # off the main thread it returns the existing logger
    "FileLogger::get_IsPlaying",      # asks Unity only on the main thread
    "FileLogger::RotateLogFile",      # TODO: the header's scene name
    "Archon.Network.NetworkTimeSync::HandleHostTick",  # multiplayer: not part of this audit yet
    "Engine.ArchonEngine::get_Instance",  # searches for the engine only on the main thread
]


def unity_managed():
    version = ""
    for line in (ROOT / "ProjectSettings" / "ProjectVersion.txt").read_text().splitlines():
        if line.startswith("m_EditorVersion:"):
            version = line.split(":", 1)[1].strip()
    for base in (os.environ.get("ProgramFiles", r"C:\Program Files"), r"C:\Program Files"):
        path = Path(base) / "Unity" / "Hub" / "Editor" / version / "Editor" / "Data" / "Managed" / "UnityEngine"
        if path.exists():
            return path
    found = glob.glob(r"C:\Program Files\Unity\Hub\Editor\*\Editor\Data\Managed\UnityEngine")
    if not found:
        sys.exit("Unity's Managed/UnityEngine folder not found")
    return Path(sorted(found)[-1])


def main():
    out = Path(tempfile.gettempdir()) / "archon-thread-audit"
    build = subprocess.run(["dotnet", "build", str(TOOL), "-c", "Release", "-o", str(out), "-nologo", "-v", "q"],
                           capture_output=True, text=True)
    if build.returncode != 0:
        sys.exit(build.stdout + build.stderr)
    cmd = ["dotnet", str(out / "ThreadAudit.dll"), "--assemblies", str(ROOT / "Library" / "ScriptAssemblies"),
           "--unity", str(unity_managed()), "--first-party", FIRST_PARTY]
    for e in ENTRIES:
        cmd += ["--entry", e]
    for i in IGNORE:
        cmd += ["--ignore", i]
    cmd += sys.argv[1:]
    sys.exit(subprocess.run(cmd).returncode)


if __name__ == "__main__":
    main()
