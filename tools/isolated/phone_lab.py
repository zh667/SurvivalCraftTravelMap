"""Run the travel map lab on the user's phone over adb, then put the phone back as it was.

python phone_lab.py [--mode look] [--limit 1500]

The phone (serial 9e6b1730) is the user's own: the script starts only when nobody has touched it for
a few minutes and stops at once if another app comes to the front while the game runs. Before the
run it moves Mods/ and the game's settings files into sctm-backup-<time>/ on the phone; afterwards it
puts them back, moves the world the lab created into that backup folder, and checks file names,
sizes and md5 sums against what was there before. Nothing is uninstalled; the game is only
force-stopped and started.

The lab (TravelMapLab, built against the package in pkg/) reads its mode from and writes
lab-result.json to /sdcard/Survivalcraft2.4_API1.9/sctm-lab/ on Android (see LabDirectory in Lab.cs).
"""
import argparse, json, re, shutil, subprocess, sys, time, zipfile
from pathlib import Path

ADB = r"E:\Develop\Android\Sdk\platform-tools\adb.exe"
SERIAL = "9e6b1730"
PACKAGE = "com.candy.survivalcraftAPI1_9"
GAME = "/sdcard/Survivalcraft2.4_API1.9"
LAB = f"{GAME}/sctm-lab"
SETTINGS = ["Settings.xml", "ModSettings.xml", "Configs.xml"]
ROOT = Path(__file__).resolve().parent
SCAPI = Path(r"D:\下载\[Windows]SurvivalcraftAPI_1.9.3.1")
NO_WINDOW = 0x08000000


def adb(*args, check=True, timeout=120):
    r = subprocess.run([ADB, "-s", SERIAL, *args], capture_output=True, text=True, encoding="utf-8",
                       errors="replace", timeout=timeout, creationflags=NO_WINDOW)
    if check and r.returncode:
        raise RuntimeError(f"adb {args}: {r.stdout} {r.stderr}")
    return r.stdout.strip()


def sh(cmd, check=True):
    return adb("shell", cmd, check=check)


def foreground():
    out = sh("dumpsys activity activities | grep -E 'mResumedActivity|topResumedActivity' | head -1", check=False)
    m = re.search(r"u0 ([\w.]+)/", out)
    return m.group(1) if m else ""


def idle_seconds():
    out = sh("dumpsys power | grep -E 'mLastUserActivityTime='", check=False)
    up = float(sh("cat /proc/uptime").split()[0])
    m = re.search(r"mLastUserActivityTime=(\d+)", out)
    if not m:
        return None
    return up - int(m.group(1)) / 1000.0


def listing(path):
    """name -> (size, md5) of the files directly in a phone folder."""
    out = sh(f"cd '{path}' 2>/dev/null && for f in *; do [ -f \"$f\" ] && echo \"$(stat -c %s \"$f\") $(md5sum \"$f\" | cut -d' ' -f1) $f\"; done", check=False)
    files = {}
    for line in out.splitlines():
        parts = line.split(" ", 2)
        if len(parts) == 3:
            files[parts[2]] = (parts[0], parts[1])
    return files


def build_lab(package):
    build = ROOT / "build-phone"
    if build.exists():
        shutil.rmtree(build)
    build.mkdir()
    with zipfile.ZipFile(package) as z:
        info = json.loads(z.read("modinfo.json").decode("utf-8-sig"))
        (build / "SurvivalcraftTravelMap.dll").write_bytes(z.read("SurvivalcraftTravelMap.dll"))
    p = subprocess.run(["dotnet", "build", str(ROOT / "TravelMapLab" / "TravelMapLab.csproj"), "-c", "Release", "--nologo", "-v", "q",
                        f"-p:TravelMapDll={build / 'SurvivalcraftTravelMap.dll'}", f"-p:ScInstall={SCAPI}", "-p:TmFlavor=scapi",
                        f"-p:OutDir={build / 'out'}\\", f"-p:BaseIntermediateOutputPath={build / 'obj'}\\"],
                       capture_output=True, text=True, encoding="utf-8", errors="replace", creationflags=NO_WINDOW)
    if p.returncode:
        print(p.stdout[-3000:])
        sys.exit("lab build failed")
    lab = build / "TravelMapLab.scmod"
    lab_info = dict(Name="TravelMapLab", Version="1.0.0", ApiVersion="1.9.2.1", ScVersion="2.4", PackageName="local.travelmaplab",
                    Author="Tests", Description="Isolated tests only", LoadOrder=1300, Dependencies={info["PackageName"]: info["Version"]})
    with zipfile.ZipFile(lab, "w") as z:
        z.write(build / "out" / "TravelMapLab.dll", "TravelMapLab.dll")
        z.writestr("modinfo.json", json.dumps(lab_info))
    return lab, info


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", default="look")
    ap.add_argument("--limit", type=int, default=1500)
    ap.add_argument("--package", default=str(ROOT / "pkg" / "SurvivalcraftTravelMap.scmod"))
    ap.add_argument("--cap", type=float, help="texel cap override (screen pixels a texel), for zoom comparisons")
    a = ap.parse_args()

    print("state", adb("get-state"))
    front = foreground()
    idle = idle_seconds()
    print("foreground", front, "idle seconds", idle)
    if front not in ("com.miui.home", PACKAGE) or (idle is not None and idle < 120):
        sys.exit("phone in use (or touched in the last 2 minutes): not starting")

    package = Path(a.package)
    lab, info = build_lab(package)
    print("package", info["Version"], "lab built")

    stamp = time.strftime("%Y%m%d-%H%M%S")
    backup = f"{GAME}/sctm-backup-{stamp}"
    before_mods = listing(f"{GAME}/Mods")
    before_settings = {k: v for k, v in listing(GAME).items() if k in SETTINGS}
    before_worlds = set(sh(f"ls {GAME}/Worlds").split())
    print("mods before", len(before_mods), "settings", sorted(before_settings), "worlds", len(before_worlds))

    sh(f"am force-stop {PACKAGE}")
    sh(f"mkdir -p {backup}/settings")
    for name in before_settings:
        sh(f"cp '{GAME}/{name}' '{backup}/settings/{name}'")
    sh(f"mv '{GAME}/Mods' '{backup}/Mods' && mkdir '{GAME}/Mods'")
    result = None
    try:
        adb("push", str(package), f"{GAME}/Mods/{package.name}", timeout=300)
        adb("push", str(lab), f"{GAME}/Mods/TravelMapLab.scmod", timeout=120)
        sh(f"rm -rf '{LAB}' && mkdir -p '{LAB}'")
        sh(f"echo '{a.mode}{f' cap={a.cap}' if a.cap else ''}' > '{LAB}/lab-mode.txt' && echo {info['Version']} > '{LAB}/lab-package-version.txt'")
        print("mods on phone", sh(f"ls -la '{GAME}/Mods'"))
        sh(f"monkey -p {PACKAGE} -c android.intent.category.LAUNCHER 1")
        started = time.time()
        while time.time() - started < a.limit:
            time.sleep(15)
            if sh(f"ls '{LAB}/lab-result.json' 2>/dev/null", check=False):
                time.sleep(3)
                result = json.loads(adb("exec-out", f"cat '{LAB}/lab-result.json'"))
                break
            front = foreground()
            if time.time() - started > 40 and front != PACKAGE:
                print("foreground is", front, "- stopping (someone may be using the phone)")
                break
            print(f"{time.time() - started:4.0f}s waiting, foreground {front}", flush=True)
        log = sh(f"tail -n 60 '{GAME}/Bugs/Game.log'", check=False)
        print("--- Game.log tail")
        print("\n".join(l for l in log.splitlines() if "TravelMap" in l or "rror" in l or "xception" in l)[-3000:])
    finally:
        sh(f"am force-stop {PACKAGE}", check=False)
        time.sleep(2)
        sh(f"rm -rf '{GAME}/Mods' && mv '{backup}/Mods' '{GAME}/Mods'", check=False)
        for name in before_settings:
            sh(f"cp '{backup}/settings/{name}' '{GAME}/{name}'", check=False)
        new_worlds = set(sh(f"ls {GAME}/Worlds").split()) - before_worlds
        for world in new_worlds:
            sh(f"mv '{GAME}/Worlds/{world}' '{backup}/{world}'", check=False)
        sh(f"mv '{LAB}' '{backup}/sctm-lab'", check=False)
        after_mods = listing(f"{GAME}/Mods")
        after_settings = {k: v for k, v in listing(GAME).items() if k in SETTINGS}
        after_worlds = set(sh(f"ls {GAME}/Worlds").split())
        print("restored: mods identical", after_mods == before_mods, "settings identical", after_settings == before_settings,
              "worlds identical", after_worlds == before_worlds, "moved worlds", sorted(new_worlds), "backup", backup)

    if result is None:
        sys.exit("no result")
    (ROOT / f"phone-result-{stamp}.json").write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    metrics = dict(result.get("metrics", {}))
    metrics.pop("textureColors", None)
    print("passed", result.get("passed"), "error", str(result.get("error"))[:600])
    print("notes", result.get("notes"))
    print("long frames", result.get("longFrames"))
    print(json.dumps(metrics, ensure_ascii=False, indent=1)[:6000])


if __name__ == "__main__":
    main()
