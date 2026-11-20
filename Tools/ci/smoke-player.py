"""Run the exact Player produced by BuildPlayer on the release host or its test device."""
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import uuid
import zipfile


def run(*args, timeout=120):
    return subprocess.run(args, check=True, timeout=timeout, text=True,
                          stdout=subprocess.PIPE).stdout.strip()


def wait_for_launch(log, guid, process, barrier=None):
    deadline = time.monotonic() + 180
    observed = barrier is None
    pattern = re.compile(r"FRAMEWORKBASE_LAUNCH ([\w-]+) ([\w-]+) (\w+) (True|False)", re.I)
    with log.open(encoding="utf-8", errors="replace") as stream:
        pending = ""
        while time.monotonic() < deadline:
            pending += stream.read()
            lines = pending.split("\n")
            pending = lines.pop()
            for line in lines:
                if not observed:
                    observed = barrier in line
                    continue
                match = pattern.search(line)
                if match and uuid.UUID(match[1]) == guid:
                    if match[3] != "LF_OK" or match[4].lower() != "true":
                        raise RuntimeError(f"LaunchFlow failed: {match[3]}")
                    return match[2]
            if process.poll() is not None:
                raise RuntimeError(f"Player or device console exited; see {log}")
            time.sleep(0.25)
    raise TimeoutError(f"LaunchFlow did not complete for {guid}; see {log}")


def main():
    guid = uuid.UUID(os.environ["SMOKE_BUILD_GUID"])
    player = Path(os.environ["SMOKE_PLAYER"]).resolve(strict=True)
    package = os.environ["SMOKE_PACKAGE"]
    target = os.environ["SMOKE_TARGET"]
    log = Path("Logs/ci") / f"candidate-{guid.hex}.log"
    log.parent.mkdir(parents=True, exist_ok=True)
    log.write_bytes(b"")
    barrier = None
    with tempfile.TemporaryDirectory() as tmp, log.open("wb") as output:
        if target == "Android":
            adb = ["adb"]
            if os.getenv("ANDROID_SERIAL"):
                adb += ["-s", os.environ["ANDROID_SERIAL"]]
            if player.suffix.lower() == ".aab":
                bundletool = ["java", "-jar", os.environ["BUNDLETOOL_JAR"]]
                selected = ["--device-id=" + os.environ["ANDROID_SERIAL"]] if os.getenv("ANDROID_SERIAL") else []
                archive = Path(tmp) / "candidate.apks"
                run(*bundletool, "build-apks", "--connected-device", "--bundle=" + str(player),
                    "--output=" + str(archive), *selected)
                run(*bundletool, "install-apks", "--apks=" + str(archive), *selected)
            else:
                run(*adb, "install", "-r", str(player))
            run(*adb, "shell", "am", "force-stop", package)
            process = subprocess.Popen([*adb, "logcat", "-T", "1", "-v", "raw",
                                        "FrameSmoke:I", "Unity:I", "*:S"], stdout=output, stderr=output)
            barrier = uuid.uuid4().hex
        elif target == "iOS":
            device = os.environ["IOS_DEVICE_ID"]
            run("xcodebuild", "-project", str(player / "Unity-iPhone.xcodeproj"),
                "-scheme", "Unity-iPhone", "-configuration", "Release", "-derivedDataPath", tmp,
                "-destination", f"id={device}", "build", timeout=1800)
            apps = list((Path(tmp) / "Build/Products/Release-iphoneos").glob("*.app"))
            if len(apps) != 1:
                raise RuntimeError("Expected one signed iOS application")
            run("xcrun", "devicectl", "device", "install", "app", "--device", device, str(apps[0]))
            process = subprocess.Popen(["xcrun", "devicectl", "device", "process", "launch",
                                        "--device", device, "--terminate-existing", "--console", package],
                                       stdout=output, stderr=output)
        elif target in ("StandaloneLinux64", "StandaloneWindows", "StandaloneWindows64", "StandaloneOSX"):
            if player.suffix.lower() == ".zip":
                with zipfile.ZipFile(player) as archive:
                    archive.extractall(tmp)
                player = Path(tmp) / os.environ["SMOKE_ENTRY"]
                if target == "StandaloneLinux64":
                    player.chmod(0o755)
            if target == "StandaloneOSX":
                import plistlib
                with (player / "Contents/Info.plist").open("rb") as plist:
                    executable = plistlib.load(plist)["CFBundleExecutable"]
                player = player / "Contents/MacOS" / executable
            # Unity writes its Player log independently of stdout.
            output.close()
            process = subprocess.Popen([str(player), "-batchmode", "-nographics", "-logFile", str(log.resolve())])
        elif os.getenv("FRAMEWORKBASE_PLAYER_SMOKE_DRIVER"):
            # The platform driver starts the candidate and forwards its Player console.
            process = subprocess.Popen([os.environ["FRAMEWORKBASE_PLAYER_SMOKE_DRIVER"], str(player)],
                                       stdout=output, stderr=output)
        else:
            raise ValueError(f"Configure FRAMEWORKBASE_PLAYER_SMOKE_DRIVER for {target}")
        try:
            if barrier:
                run(*adb, "shell", "log", "-t", "FrameSmoke", barrier)
                run(*adb, "shell", "monkey", "-p", package, "1")
            launch_id = wait_for_launch(log, guid, process, barrier)
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            if target == "Android":
                run(*adb, "shell", "am", "force-stop", package)
    report = dict(buildGuid=guid.hex, runId=launch_id, releaseId=os.environ["SMOKE_RELEASE"],
                  gitCommit=run("git", "rev-parse", "HEAD"), target=target, endReason="LF_OK")
    Path(os.environ["SMOKE_REPORT"]).write_text(json.dumps(report), encoding="utf-8")


if __name__ == "__main__":
    main()
