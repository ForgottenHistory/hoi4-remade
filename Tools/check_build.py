"""Compile the game layer (Assembly-CSharp) outside Unity, to catch C# errors without switching to the editor.

    python Tools/check_build.py                      # the game layer
    python Tools/check_build.py MapAssembly          # one engine project (Core, MapAssembly, StarterKit...)
    python Tools/check_build.py --with Scripting     # the game layer against engine projects as they are now
    python Tools/check_build.py --with Core,Scripting MapAssembly

Builds a temporary copy of the Unity-generated csproj with `dotnet build`: the engine projects are referenced as the
DLLs Unity last compiled (Library/ScriptAssemblies), plus the packages the engine projects normally bring in. Every
.cs file of the project is compiled, listed or not (Unity lists a new file only after it regenerates the csproj):
everything under Assets/Game for the game layer, everything under an engine project's asmdef folder for it.
--with builds the named engine projects first (in the order given) and references those fresh DLLs instead of
Unity's, so an engine change can be checked with the game code that uses it before Unity compiles.
Prints the errors and exits 1 when there are any. Needs the .NET SDK and the editor opened once (csproj, Library/).
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ASM = ROOT / "Library" / "ScriptAssemblies"
BS = "\\"


def ref(name, path):
    return f'<Reference Include="{name}"><HintPath>{path}</HintPath></Reference>'


def asmdef_dir(project):
    """The folder of the engine project's .asmdef (its sources), or None."""
    for f in (ROOT / "Assets").rglob("*.asmdef"):
        try:
            if json.loads(f.read_text(encoding="utf-8-sig")).get("name") == project:
                return f.parent
        except (json.JSONDecodeError, OSError):
            continue
    return None


def sources(project):
    """Every .cs file of the project (nested asmdef folders, like Tests, belong to their own project)."""
    if project == "Assembly-CSharp":
        return sorted((ROOT / "Assets" / "Game").rglob("*.cs"))
    folder = asmdef_dir(project)
    if folder is None:
        return []
    nested = {f.parent for f in folder.rglob("*.asmdef")} - {folder}
    return sorted(p for p in folder.rglob("*.cs") if not any(n in p.parents for n in nested))


def build(project, fresh, work):
    """dotnet build the project into work/<project>; returns (errors, dll path)."""
    csproj = ROOT / f"{project}.csproj"
    if not csproj.exists() or not ASM.exists():
        sys.exit(f"{project}.csproj or Library/ScriptAssemblies missing: open the project in Unity once")
    s = csproj.read_text(encoding="utf-8-sig")
    dll = lambda name: fresh.get(name, ASM / (name + ".dll"))
    s = re.sub(r'<ProjectReference Include="([^"]+)\.csproj"\s*/>', lambda m: ref(m.group(1), dll(m.group(1))), s)
    s = re.sub(r'<ProjectReference Include="([^"]+)\.csproj">.*?</ProjectReference>',
               lambda m: ref(m.group(1), dll(m.group(1))), s, flags=re.S)
    # the referenced engine DLLs Unity built, swapped for the fresh ones
    for name, path in fresh.items():
        s = re.sub(r'<Reference Include="' + re.escape(name) + r'">\s*<HintPath>[^<]*</HintPath>\s*</Reference>',
                   lambda m, r=ref(name, path): r, s)
    files = sources(project)
    if files:   # every source, listed or not: drop the listed ones and add them all
        s = re.sub(r'<Compile Include="[^"]*\.cs"\s*/>', "", s)
    s = s.replace('<Compile Include="Assets', f'<Compile Include="{ROOT}{BS}Assets')
    s = s.replace('<HintPath>Library' + BS, f'<HintPath>{ROOT}{BS}Library{BS}')  # relative to the csproj, which moves
    s = s.replace('<HintPath>Assets' + BS, f'<HintPath>{ROOT}{BS}Assets{BS}')    # plugin DLLs in the project (Lua.dll)
    extra = "".join(f'<Compile Include="{p}" />' for p in files)
    newtonsoft = next(iter(sorted((ROOT / "Library" / "PackageCache").glob("com.unity.nuget.newtonsoft-json@*/Runtime/Newtonsoft.Json.dll"))), None)
    for name in ("Unity.Collections", "Unity.Mathematics", "Unity.Burst"):
        if (ASM / f"{name}.dll").exists() and f'Include="{name}"' not in s:
            extra += ref(name, ASM / f"{name}.dll")
    if newtonsoft and 'Include="Newtonsoft.Json"' not in s:
        extra += ref("Newtonsoft.Json", newtonsoft)
    s = s.replace("<ItemGroup>", "<ItemGroup>" + extra, 1)

    out = work / project
    out.mkdir(parents=True, exist_ok=True)
    (out / f"{project}.csproj").write_text(s, encoding="utf-8")
    r = subprocess.run(["dotnet", "build", str(out / f"{project}.csproj"), "-nologo", "-v:q",
                        f"-p:OutputPath={out / 'bin'}{BS}", f"-p:BaseIntermediateOutputPath={out / 'obj'}{BS}"],
                       capture_output=True, text=True)
    errors = sorted({re.sub(r"\s*\[[^\]]*\.csproj\]$", "", l.strip()) for l in r.stdout.splitlines() if ": error " in l})
    if r.returncode and not errors:
        errors = [l.strip() for l in r.stdout.splitlines()[-5:] if l.strip()]
    return errors, out / "bin" / f"{project}.dll"


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("project", nargs="?", default="Assembly-CSharp")
    ap.add_argument("--with", dest="fresh", default="", help="engine projects to build first and use (comma separated)")
    a = ap.parse_args()
    work = Path(tempfile.mkdtemp(prefix="hoi4_check_build_"))
    try:
        fresh = {}
        for name in [n for n in a.fresh.split(",") if n]:
            errors, dll = build(name, fresh, work)
            if errors:
                for e in errors:
                    print(e)
                print(f"{len(errors)} error(s) in {name}")
                sys.exit(1)
            fresh[name] = dll
        errors, _ = build(a.project, fresh, work)
        for e in errors:
            print(e)
        print(f"{len(errors)} error(s)")
        sys.exit(1 if errors else 0)
    finally:
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()
