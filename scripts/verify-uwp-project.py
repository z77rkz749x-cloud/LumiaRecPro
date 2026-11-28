#!/usr/bin/env python3
"""
Static verification suite for LumiaRec Pro (Windows 10 Mobile 10.0.10240.0 ARM32).
Validates .sln/.csproj consistency, 10240-safe XAML & C# 7.3 syntax,
Package.appxmanifest rules, PNG asset signatures & dimensions, and 1:1 file bijection.
"""

import os
import re
import struct
import sys
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SLN_PATH = os.path.join(ROOT, "LumiaRecPro.sln")
PROJ_DIR = os.path.join(ROOT, "LumiaRecPro")
CSPROJ_PATH = os.path.join(PROJ_DIR, "LumiaRecPro.csproj")
MANIFEST_PATH = os.path.join(PROJ_DIR, "Package.appxmanifest")
RD_XML_PATH = os.path.join(PROJ_DIR, "Properties", "Default.rd.xml")

EXPECTED_PNGS = {
    "Assets/StoreLogo.png": (50, 50),
    "Assets/Square44x44Logo.png": (44, 44),
    "Assets/Square44x44Logo.scale-200.png": (88, 88),
    "Assets/Square71x71Logo.png": (71, 71),
    "Assets/Square150x150Logo.png": (150, 150),
    "Assets/Square150x150Logo.scale-200.png": (300, 300),
    "Assets/Wide310x150Logo.png": (310, 150),
    "Assets/Square310x310Logo.png": (310, 310),
    "Assets/SplashScreen.png": (620, 300),
    "Assets/BadgeLogo.png": (24, 24),
    "Assets/BadgeLogo.scale-200.png": (48, 48),
}

errors = []


def err(msg):
    errors.append(msg)


def rel(path):
    return os.path.relpath(path, ROOT)


def parse_xml(path):
    try:
        return ET.parse(path).getroot()
    except ET.ParseError as ex:
        err(f"XML parse error in {rel(path)}: {ex}")
        return None


def strip_ns(tag):
    return tag.split("}", 1)[-1] if "}" in tag else tag


def check_csproj_and_sln():
    root = parse_xml(CSPROJ_PATH)
    if root is None:
        return set()

    ns = {"ms": "http://schemas.microsoft.com/developer/msbuild/2003"}
    csproj_text = open(CSPROJ_PATH, "r", encoding="utf-8").read()

    guid_el = root.find(".//ms:ProjectGuid", ns)
    proj_guid = (guid_el.text or "").strip() if guid_el is not None else ""
    if not proj_guid:
        err("LumiaRecPro.csproj missing <ProjectGuid>")
    elif os.path.exists(SLN_PATH):
        sln_text = open(SLN_PATH, "r", encoding="utf-8").read()
        if proj_guid.upper() not in sln_text.upper():
            err(f"LumiaRecPro.sln does not reference ProjectGuid {proj_guid}")
    else:
        err("Missing LumiaRecPro.sln")

    min_ver = root.find(".//ms:TargetPlatformMinVersion", ns)
    if min_ver is None or (min_ver.text or "").strip() != "10.0.10240.0":
        err("LumiaRecPro.csproj must set TargetPlatformMinVersion = 10.0.10240.0")

    lang = root.find(".//ms:LangVersion", ns)
    if lang is None or (lang.text or "").strip() != "7.3":
        err("LumiaRecPro.csproj must set LangVersion = 7.3")

    for flag in (
        "<AppxOSMinVersionReplaceManifestVersion>false</AppxOSMinVersionReplaceManifestVersion>",
        "<AppxOSMaxVersionTestedReplaceManifestVersion>false</AppxOSMaxVersionTestedReplaceManifestVersion>",
        "<DisableEmbeddedXbf>true</DisableEmbeddedXbf>",
    ):
        if flag not in csproj_text:
            err(f"LumiaRecPro.csproj missing required 10240 MSBuild flag: {flag}")

    arm_debug = False
    arm_release_native = False
    for pg in root.findall(".//ms:PropertyGroup", ns):
        cond = pg.attrib.get("Condition", "")
        if "'Debug|ARM'" in cond:
            arm_debug = True
        if "'Release|ARM'" in cond:
            nat = pg.find("ms:UseDotNetNativeToolchain", ns)
            if nat is not None and (nat.text or "").strip().lower() == "true":
                arm_release_native = True
    if not arm_debug:
        err("LumiaRecPro.csproj missing Debug|ARM PropertyGroup")
    if not arm_release_native:
        err("LumiaRecPro.csproj Release|ARM must enable UseDotNetNativeToolchain=true")

    found_uwp_pkg = None
    for pr in root.findall(".//ms:PackageReference", ns):
        inc = pr.attrib.get("Include", "")
        ver_el = pr.find("ms:Version", ns)
        ver = (ver_el.text or "").strip() if ver_el is not None else pr.attrib.get("Version", "")
        if inc == "Microsoft.NETCore.UniversalWindowsPlatform":
            found_uwp_pkg = ver
    if found_uwp_pkg != "6.2.14":
        err(f"LumiaRecPro.csproj must reference Microsoft.NETCore.UniversalWindowsPlatform 6.2.14 (found {found_uwp_pkg})")

    declared_compile = set()
    declared_xaml = set()
    declared_content = set()
    conditional_content = set()
    declared_manifest = set()

    for el in root.findall(".//ms:Compile", ns):
        inc = el.attrib.get("Include", "").replace("\\", "/")
        if inc:
            declared_compile.add(inc)
    for el in root.findall(".//ms:Page", ns) + root.findall(".//ms:ApplicationDefinition", ns):
        inc = el.attrib.get("Include", "").replace("\\", "/")
        if inc:
            declared_xaml.add(inc)
    for el in root.findall(".//ms:Content", ns):
        inc = el.attrib.get("Include", "").replace("\\", "/")
        cond = el.attrib.get("Condition", "")
        if inc:
            declared_content.add(inc)
            if "Exists(" in cond:
                conditional_content.add(inc)
    for el in root.findall(".//ms:AppxManifest", ns):
        inc = el.attrib.get("Include", "").replace("\\", "/")
        if inc:
            declared_manifest.add(inc)

    disk_cs = set()
    disk_xaml = set()
    disk_png = set()

    for dirpath, dirnames, filenames in os.walk(PROJ_DIR):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj", "AppPackages", "BundleArtifacts")]
        for fn in filenames:
            full = os.path.join(dirpath, fn)
            r = os.path.relpath(full, PROJ_DIR).replace("\\", "/")
            if fn.endswith(".cs"):
                disk_cs.add(r)
            elif fn.endswith(".xaml"):
                disk_xaml.add(r)
            elif fn.endswith(".png"):
                disk_png.add(r)

    for missing in sorted(disk_cs - declared_compile):
        err(f".cs file on disk missing from LumiaRecPro.csproj <Compile>: {missing}")
    for extra in sorted(declared_compile - disk_cs):
        err(f"LumiaRecPro.csproj <Compile> missing on disk: {extra}")

    for missing in sorted(disk_xaml - declared_xaml):
        err(f".xaml file on disk missing from LumiaRecPro.csproj <Page>/<ApplicationDefinition>: {missing}")
    for extra in sorted(declared_xaml - disk_xaml):
        err(f"LumiaRecPro.csproj <Page>/<ApplicationDefinition> missing on disk: {extra}")

    for missing in sorted(disk_png - declared_content):
        err(f".png asset on disk missing from LumiaRecPro.csproj <Content>: {missing}")
    for c in sorted(declared_content - conditional_content):
        if not os.path.isfile(os.path.join(PROJ_DIR, c)):
            err(f"LumiaRecPro.csproj <Content> missing on disk: {c}")

    if "Package.appxmanifest" not in declared_manifest:
        err("LumiaRecPro.csproj must include <AppxManifest Include=\"Package.appxmanifest\" />")
    if "Properties/Default.rd.xml" not in declared_content:
        err("LumiaRecPro.csproj must include <Content Include=\"Properties\\Default.rd.xml\" />")

    return declared_content | declared_xaml


def check_png_assets():
    for rel_png, (exp_w, exp_h) in EXPECTED_PNGS.items():
        full = os.path.join(PROJ_DIR, rel_png)
        if not os.path.isfile(full):
            err(f"Missing expected PNG asset: {rel_png}")
            continue
        with open(full, "rb") as f:
            header = f.read(24)
        if len(header) < 24 or header[:8] != b"\x89PNG\r\n\x1a\n" or header[12:16] != b"IHDR":
            err(f"Invalid PNG header in {rel_png}")
            continue
        w, h = struct.unpack(">II", header[16:24])
        if (w, h) != (exp_w, exp_h):
            err(f"PNG dimension mismatch for {rel_png}: expected {exp_w}x{exp_h}, found {w}x{h}")


def check_manifest(known_targets):
    root = parse_xml(MANIFEST_PATH)
    if root is None:
        return

    manifest_text = open(MANIFEST_PATH, "r", encoding="utf-8").read()
    for ns_tok in ("uap4", "uap5", "rescap"):
        if ns_tok in manifest_text:
            err(f"Post-10240 namespace '{ns_tok}' found in Package.appxmanifest")

    found_tdf = False
    found_phone = False
    found_app = False

    for el in root.iter():
        tag = strip_ns(el.tag)
        if tag == "TargetDeviceFamily":
            found_tdf = True
            if el.attrib.get("MinVersion") != "10.0.10240.0":
                err("Package.appxmanifest TargetDeviceFamily MinVersion must be 10.0.10240.0")
        elif tag == "PhoneIdentity":
            found_phone = True
        elif tag == "Application":
            found_app = True
            if el.attrib.get("EntryPoint") != "LumiaRecPro.App":
                err("Package.appxmanifest Application EntryPoint must be LumiaRecPro.App")
        elif tag in ("Logo", "VisualElements", "DefaultTile", "SplashScreen", "LockScreen"):
            attrs_to_check = []
            if tag == "Logo" and el.text:
                attrs_to_check.append(el.text.strip())
            for k in ("Square150x150Logo", "Square44x44Logo", "Wide310x150Logo", "Square71x71Logo", "Square310x310Logo", "Image", "BadgeLogo"):
                if k in el.attrib:
                    attrs_to_check.append(el.attrib[k])
            for asset_rel in attrs_to_check:
                norm = asset_rel.replace("\\", "/")
                if norm not in known_targets or not os.path.isfile(os.path.join(PROJ_DIR, norm)):
                    err(f"Manifest asset '{asset_rel}' missing from project or disk")

    if not found_tdf:
        err("Package.appxmanifest missing TargetDeviceFamily")
    if not found_phone:
        err("Package.appxmanifest missing mp:PhoneIdentity")
    if not found_app:
        err("Package.appxmanifest missing Application element")

    parse_xml(RD_XML_PATH)


def check_xaml_files():
    forbidden_tokens = [
        "Microsoft.UI.Xaml",
        "xmlns:muxc",
        "xmlns:uap4",
        "xmlns:uap5",
        "NavigationView",
        "AcrylicBrush",
        "RevealBrush",
        "SwipeControl",
        "RefreshContainer",
        "PersonPicture",
        "ItemsRepeater",
        "ContextFlyout",
        "DefaultLabelPosition",
        "PlaceholderForeground",
        "KeyboardAccelerators",
        "BackgroundSizing",
        "MenuFlyoutItem.Icon",
        "MediaPlayerElement",
        "muxc:",
        "x:DefaultBindMode",
        "x:Load",
    ]
    forbidden_attr_regexes = [
        (re.compile(r"(?<![A-Za-z])Spacing="), "Spacing="),
        (re.compile(r"(?<![A-Za-z])RowSpacing="), "RowSpacing="),
        (re.compile(r"(?<![A-Za-z])ColumnSpacing="), "ColumnSpacing="),
    ]

    for dirpath, dirnames, filenames in os.walk(PROJ_DIR):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for fn in filenames:
            if not fn.endswith(".xaml"):
                continue
            full = os.path.join(dirpath, fn)
            root = parse_xml(full)
            if root is None:
                continue

            text = open(full, "r", encoding="utf-8").read()
            for tok in forbidden_tokens:
                if tok in text:
                    err(f"Forbidden post-10240 XAML token '{tok}' in {rel(full)}")
            for pattern, desc in forbidden_attr_regexes:
                if pattern.search(text):
                    err(f"Forbidden post-10240 XAML attribute '{desc}' in {rel(full)}")

            for el in root.iter():
                tag = strip_ns(el.tag)
                if tag == "Border":
                    for child in list(el):
                        if "VisualStateGroups" in strip_ns(child.tag):
                            err(f"VisualStateManager.VisualStateGroups must be inside a Panel (like Grid), not directly inside <Border>, in {rel(full)}")
                if tag in ("Grid", "StackPanel", "RelativePanel"):
                    for attr in ("Padding", "BorderBrush", "BorderThickness", "CornerRadius", "Spacing", "BackgroundSizing"):
                        if attr in el.attrib:
                            err(f"{attr} directly on <{tag}> is invalid on 10.0.10240 in {rel(full)}")
                if tag in ("Button", "TextBox", "PasswordBox", "AutoSuggestBox") and "CornerRadius" in el.attrib:
                    err(f"CornerRadius directly on <{tag}> is invalid on 10.0.10240 in {rel(full)}")
                if tag == "ResourceDictionary":
                    seen_implicit = False
                    seen_prop_elem = False
                    for child in list(el):
                        ctag = strip_ns(child.tag)
                        if ctag.startswith("ResourceDictionary."):
                            if seen_implicit:
                                seen_prop_elem = True
                        else:
                            if seen_prop_elem:
                                err(f"Split ResourceDictionary._Items around property element (WMC0035) in {rel(full)}")
                            seen_implicit = True


def strip_cs_strings_and_comments(src):
    out = []
    i = 0
    n = len(src)
    while i < n:
        ch = src[i]
        nxt = src[i + 1] if i + 1 < n else ""
        if ch == "/" and nxt == "/":
            while i < n and src[i] != "\n":
                i += 1
            continue
        if ch == "/" and nxt == "*":
            i += 2
            while i + 1 < n and not (src[i] == "*" and src[i + 1] == "/"):
                i += 1
            i += 2
            continue
        if ch == "@" and nxt == '"':
            i += 2
            while i < n:
                if src[i] == '"' and (i + 1 < n and src[i + 1] == '"'):
                    i += 2
                elif src[i] == '"':
                    i += 1
                    break
                else:
                    i += 1
            out.append(" ")
            continue
        if ch == '"':
            i += 1
            while i < n:
                if src[i] == "\\" and i + 1 < n:
                    i += 2
                elif src[i] == '"':
                    i += 1
                    break
                else:
                    i += 1
            out.append(" ")
            continue
        if ch == "'":
            i += 1
            while i < n:
                if src[i] == "\\" and i + 1 < n:
                    i += 2
                elif src[i] == "'":
                    i += 1
                    break
                else:
                    i += 1
            out.append(" ")
            continue
        out.append(ch)
        i += 1
    return "".join(out)


def check_csharp_files():
    for dirpath, dirnames, filenames in os.walk(PROJ_DIR):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for fn in filenames:
            if not fn.endswith(".cs"):
                continue
            full = os.path.join(dirpath, fn)
            raw = open(full, "r", encoding="utf-8").read()
            stripped = strip_cs_strings_and_comments(raw)

            if re.search(r"^\s*namespace\s+[A-Za-z0-9_.]+\s*;\s*$", stripped, re.MULTILINE):
                err(f"File-scoped namespace (C# 10+) not allowed in {rel(full)}")
            if re.search(r"\busing\s+var\b", stripped):
                err(f"'using var' (C# 8+) not allowed in {rel(full)}")
            if "??=" in stripped:
                err(f"'??=' (C# 8+) not allowed in {rel(full)}")
            if re.search(r"\b(?:public|internal|private)\s+(?:sealed\s+)?record\b", stripped):
                err(f"record type (C# 9+) not allowed in {rel(full)}")
            if re.search(r"\bis\s+not\s+null\b|\bis\s+null\b", stripped):
                err(f"'is [not] null' (C# 9+) not allowed in {rel(full)}")
            if "#nullable" in raw:
                err(f"#nullable directive (C# 8+) not allowed in {rel(full)}")
            if "System.Text.Json" in raw:
                err(f"System.Text.Json is unavailable on UWP 10240 in {rel(full)}")

            for pat, desc in (
                (r"\bOnBackgroundActivated\b", "14393+ OnBackgroundActivated"),
                (r"\bPrelaunchActivated\b", "10586+ PrelaunchActivated"),
                (r"\bCloseButtonText\b|\bContentDialogButton\b", "15063+ ContentDialog API"),
                (r"\bSecurityElement\b", "netstandard2.0-only SecurityElement"),
                (r"\bGetInvalidFileNameChars\b", "non-10240 GetInvalidFileNameChars"),
            ):
                if re.search(pat, stripped):
                    err(f"Post-10240 API ({desc}) not allowed in {rel(full)}")

            if re.search(r"\b(StatusBar|HardwareButtons)\b", stripped) and "ApiInformation.IsTypePresent" not in raw:
                err(f"StatusBar/HardwareButtons in {rel(full)} must be guarded by ApiInformation.IsTypePresent")

            depth = 0
            for ch in stripped:
                if ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
                    if depth < 0:
                        err(f"Unbalanced closing brace in {rel(full)}")
                        break
            if depth > 0:
                err(f"Unclosed curly brace (depth={depth}) in {rel(full)}")


def check_native_engine():
    cpp_path = os.path.join(ROOT, "NativeCaptureEngine", "LumiaCaptureEngine.cpp")
    if not os.path.isfile(cpp_path):
        err("Missing NativeCaptureEngine/LumiaCaptureEngine.cpp")
        return
    raw = open(cpp_path, "r", encoding="utf-8").read()
    stripped = strip_cs_strings_and_comments(raw)
    depth = 0
    for ch in stripped:
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth < 0:
                err("Unbalanced closing brace in NativeCaptureEngine/LumiaCaptureEngine.cpp")
                return
    if depth != 0:
        err(f"Unclosed curly brace (depth={depth}) in NativeCaptureEngine/LumiaCaptureEngine.cpp")


def main():
    known_targets = check_csproj_and_sln()
    check_png_assets()
    check_manifest(known_targets)
    check_xaml_files()
    check_csharp_files()
    check_native_engine()

    if errors:
        print(f"VALIDATION FAILED ({len(errors)} error(s)):", file=sys.stderr)
        for e in errors:
            print(f"  - {e}", file=sys.stderr)
        return 1

    print("LumiaRec Pro UWP 10.0.10240 ARM32 / C# 7.3 / Manifest / Assets validation PASSED (0 errors).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
