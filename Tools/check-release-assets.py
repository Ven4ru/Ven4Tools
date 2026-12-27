"""Проверка состава опубликованных выпусков по ответу gh api --paginate --slurp."""

import json
import re
import sys


def expected(tag):
    match = re.fullmatch(r"(linux-|launcher-)?v(\d+\.\d+\.\d+)", tag)
    if not match:
        return ()
    kind, version = match.groups()
    if kind == "launcher-":
        setup = f"Ven4Tools.Setup-{version}"
        return (setup + ".exe", setup + "-win10legacy.exe")
    if kind == "linux-":
        return (
            f"Ven4Tools-Linux-{version}.tar.gz",
            f"ven4tools_{version}_amd64.deb",
            f"ven4tools-{version}-1.x86_64.rpm",
            "SHA256SUMS",
            "SHA256SUMS.sig",
        )
    base = f"Ven4Tools-Client-{version}"
    return (base + ".zip", base + "-win10legacy.zip", base + "-lang-en.json")


def check(pages):
    # С 7.0.0 есть обе редакции Windows. Старые выпуски имели другой состав.
    # Linux до 8.0.0 выпускался в бета-версии без обязательной подписи SHA256SUMS.
    errors = []
    checked = 0
    for page in pages:
        for release in page:
            if release["draft"] or release["prerelease"]:
                continue
            tag = release["tag_name"]
            required = expected(tag)
            if not required:
                continue
            version = tuple(map(int, tag.split("v")[-1].split(".")))
            if tag.startswith("launcher-"):
                if version < (4, 0, 0):
                    continue
            elif version < (7, 0, 0) or (tag.startswith("linux-") and version < (8, 0, 0)):
                continue
            checked += 1
            assets = {asset["name"]: asset for asset in release["assets"]}
            for name in required:
                asset = assets.get(name)
                if not asset or asset["state"] != "uploaded" or asset["size"] <= 0:
                    errors.append(f"{tag}: отсутствует или не загружен {name}")
    if not checked:
        errors.append("Нет опубликованных выпусков для проверки")
    print(f"Проверено выпусков: {checked}")
    return errors


if __name__ == "__main__":
    errors = check(json.load(sys.stdin))
    for error in errors:
        print(f"::error::{error}")
    sys.exit(bool(errors))
