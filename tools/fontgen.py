"""Convert the Geist / Geist Mono variable TTFs into the static TTF instances
SaltLauncher embeds. GDI+ reads neither woff2 nor the variable 'wght' axis, and
its font loader silently rejects the outlines fontTools produces when it
de-compresses basalt's woff2 bundles — so the instances are built from the
authoritative TTF sources instead (same faces basalt ships as
serve/web/fonts/geist-*-wght.woff2).

Sources (SIL OFL 1.1 — see fonts/OFL.txt). Download once into a source dir:
  https://raw.githubusercontent.com/google/fonts/main/ofl/geist/Geist%5Bwght%5D.ttf
  https://raw.githubusercontent.com/google/fonts/main/ofl/geistmono/GeistMono%5Bwght%5D.ttf

Usage:  python -I tools/fontgen.py <source-dir> <out-dir>

Outputs (named for the family names Program.cs resolves against):
  geist-400.ttf        family "Geist"            subfamily "Regular"
  geist-500.ttf        family "Geist Medium"     subfamily "Regular"
  geist-700.ttf        family "Geist"            subfamily "Bold"      (pairs with 400)
  geist-mono-400.ttf   family "Geist Mono"       subfamily "Regular"
  geist-mono-500.ttf   family "Geist Mono Medium" subfamily "Regular"
"""
import os
import sys

from fontTools.ttLib import TTFont
from fontTools.varLib import instancer

# weight -> (family, subfamily, postscript, full name)
NAMES = {
    400: ("Geist", "Regular", "Geist-Regular", "Geist"),
    500: ("Geist Medium", "Regular", "Geist-Medium", "Geist Medium"),
    700: ("Geist", "Bold", "Geist-Bold", "Geist Bold"),
}
MONO_NAMES = {
    400: ("Geist Mono", "Regular", "GeistMono-Regular", "Geist Mono"),
    500: ("Geist Mono Medium", "Regular", "GeistMono-Medium", "Geist Mono Medium"),
}

JOBS = [
    ("Geist[wght].ttf", 400, NAMES, "geist-400.ttf"),
    ("Geist[wght].ttf", 500, NAMES, "geist-500.ttf"),
    ("Geist[wght].ttf", 700, NAMES, "geist-700.ttf"),
    ("GeistMono[wght].ttf", 400, MONO_NAMES, "geist-mono-400.ttf"),
    ("GeistMono[wght].ttf", 500, MONO_NAMES, "geist-mono-500.ttf"),
]

# variable-font machinery that must not survive into a static instance; STAT in
# particular would let GDI re-derive family names from axis instances instead of
# the name table we set below.
DROP = ("fvar", "gvar", "HVAR", "MVAR", "VVAR", "avar", "STAT")


def set_win_name(name_table, name_id, value):
    # GDI/WinForms read the Windows (3,1,0x409) records; drop any stale
    # platform records for the ids we rewrite so nothing old shadows them.
    name_table.names = [r for r in name_table.names
                        if not (r.nameID == name_id and r.platformID != 3)]
    name_table.setName(value, name_id, 3, 1, 0x409)


def main():
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    src_dir, out_dir = sys.argv[1], sys.argv[2]
    os.makedirs(out_dir, exist_ok=True)

    for src_name, weight, names, out_name in JOBS:
        src = os.path.join(src_dir, src_name)
        font = TTFont(src)
        inst = instancer.instantiateVariableFont(font, {"wght": weight}, inplace=True)
        for t in DROP:
            if t in inst:
                del inst[t]

        family, subfamily, ps, full = names[weight]
        nt = inst["name"]
        set_win_name(nt, 1, family)
        set_win_name(nt, 2, subfamily)
        set_win_name(nt, 3, ps + ";unique")
        set_win_name(nt, 4, full)
        set_win_name(nt, 6, ps)
        if nt.getDebugName(16) is not None:
            set_win_name(nt, 16, family.replace(" Medium", "").replace(" Bold", ""))
            set_win_name(nt, 17, subfamily)

        os2 = inst["OS/2"]
        os2.usWeightClass = weight
        sel = os2.fsSelection
        sel &= ~(0x0020 | 0x0040)  # clear BOLD / REGULAR bits
        os2.fsSelection = sel | (0x0020 if weight >= 600 else 0x0040)
        head = inst["head"]
        head.macStyle = (head.macStyle & ~0x0001) | (0x0001 if weight >= 600 else 0)

        out = os.path.join(out_dir, out_name)
        inst.save(out)

        # verify: reload, report identity and that the variable machinery is gone
        chk = TTFont(out)
        nt2 = chk["name"]
        leftovers = [t for t in DROP if t in chk]
        print("%-22s %6d bytes  family=%r sub=%r weight=%d  var-tables=%s" % (
            out_name, os.path.getsize(out), nt2.getDebugName(1),
            nt2.getDebugName(2), chk["OS/2"].usWeightClass, leftovers or "none"))

    return 0


if __name__ == "__main__":
    sys.exit(main())