#!/usr/bin/env bash
# Smoke test of a published itbeditor-cli executable (trimmed single file): every command once, with
# results checked against dtc, mkimage, dumpimage and fdtoverlay where those are installed.
#   tests/cli-smoke.sh path/to/itbeditor-cli
set -euo pipefail
CLI=$(cd "$(dirname "$1")" && pwd)/$(basename "$1")
DATA=$(cd "$(dirname "$0")/ItbEditor.Core.Tests/Data" && pwd)
W=$(mktemp -d)
trap 'rm -rf "$W"' EXIT
cd "$W"
export SOURCE_DATE_EPOCH=1700000000
have() { command -v "$1" >/dev/null 2>&1; }
step() { echo "== $*"; }

"$CLI" --version

step "compile / decompile"
"$CLI" compile -@ "$DATA/overlay/base.dts" -o base.dtb
cmp base.dtb "$DATA/overlay/base.dtb"
"$CLI" decompile base.dtb -o back.dts
"$CLI" compile -@ back.dts -o back.dtb
"$CLI" diff base.dtb back.dtb -q
if have dtc; then
  dtc -q -@ -I dts -O dtb -o dtc.dtb "$DATA/overlay/base.dts"
  cmp dtc.dtb base.dtb
  dtc -q -@ -I dts -O dtb -o dtc-back.dtb back.dts
  cmp dtc-back.dtb base.dtb
  echo "same bytes as dtc"
fi

step "check"
# the overlay test base has two findings; dtc -I dtb reports the same ones
if "$CLI" check base.dtb 2> check.txt; then echo "base.dtb has findings"; exit 1; fi
grep -q 'Warning (graph_port): /client: graph port node name' check.txt
if have dtc; then
  # the findings; which checks depend on which changes between dtc versions (the program follows 1.7.0),
  # so the "Failed prerequisite" lines are left out
  dtc -I dtb -O dtb -o /dev/null base.dtb 2> dtc-check.txt || true
  findings() { sed 's/^[^:]*: //' "$1" | grep -v 'Failed prerequisite' | sort; }
  diff <(findings check.txt) <(findings dtc-check.txt)
  echo "same findings as $(dtc --version | head -1)"
fi
"$CLI" check base.dtb -W no-gpios_property -W no-graph_port

step "overlay"
"$CLI" overlay base.dtb "$DATA/overlay/overlay.dtbo" "$DATA/overlay/second.dtbo" --libfdt-phandles -o merged.dtb
"$CLI" diff merged.dtb "$DATA/overlay/expected-two.dtb" -q
if have fdtoverlay; then
  fdtoverlay -i base.dtb -o fo.dtb "$DATA/overlay/overlay.dtbo" "$DATA/overlay/second.dtbo"
  "$CLI" diff merged.dtb fo.dtb -q
  echo "same tree as fdtoverlay"
fi

step "build / extract"
cp "$DATA/sig/signed.its" .
cp "$DATA/sample.bin.gz" kernel.bin
cp base.dtb board.dtb
cp "$DATA/sample.bin" rd.bin
"$CLI" build signed.its -o unsigned.itb
"$CLI" build signed.its -E -B 0x100 -o ext.itb
"$CLI" info ext.itb
"$CLI" extract ext.itb -d out
cmp out/kernel-1.bin.gz kernel.bin
cmp out/fdt-1.dtb board.dtb
cmp out/ramdisk-1.cpio rd.bin
"$CLI" extract ext.itb -i kernel-1 -x -o kernel.raw
cmp kernel.raw "$DATA/sample.bin"
"$CLI" extract ext.itb --its src/re.its
"$CLI" build src/re.its -E -B 0x100 -o re.itb
cmp re.itb ext.itb
if have mkimage; then
  mkimage -f signed.its mk.itb >/dev/null
  "$CLI" diff unsigned.itb mk.itb -q
  echo "same content as mkimage"
fi
if have dumpimage; then
  dumpimage -T flat_dt -p 0 -o dump0 ext.itb >/dev/null
  cmp dump0 kernel.bin
fi

step "sign / verify"
cp "$DATA/sig/base.dtb" u-boot.dtb
"$CLI" build signed.its -k "$DATA/sig/keys" -K u-boot.dtb -o signed.itb
"$CLI" verify signed.itb -k "$DATA/sig/keys" -s
"$CLI" verify signed.itb -k u-boot.dtb -s
"$CLI" verify "$DATA/sig/mkimage-signed.itb" -k "$DATA/sig/keys" -c conf-ec -s -q
# mkimage -r marked all three keys of uboot.dtb required, so U-Boot boots no configuration
if "$CLI" verify "$DATA/sig/mkimage-signed.itb" -k "$DATA/sig/uboot.dtb" -c conf-ec -q; then
  echo "conf-ec must fail: uboot.dtb requires all three keys"; exit 1
fi
"$CLI" keygen -d keys -t rsa3072 k1
"$CLI" keygen -d keys -t ecdsa384 k2
"$CLI" sign ext.itb -k keys/k1.key --add sha384 --padding pss -o k1.itb
# a new signature node changes what the k1 signatures cover: refused, unless k1 signs again
if "$CLI" sign k1.itb -k keys/k2.pem --add sha384 --images; then
  echo "adding nodes that break the k1 signatures must fail"; exit 1
fi
"$CLI" sign k1.itb -k keys/k1.key -k keys/k2.pem --add sha384 --key-name k2 --images
"$CLI" verify k1.itb -k keys -q
cp base.dtb keys.dtb
"$CLI" add-key keys.dtb -k keys/k1.crt -r conf
"$CLI" verify k1.itb -k keys.dtb -c conf-rsa -q

step "compress / decompress"
for t in gzip lzma lz4 zstd bzip2; do
  "$CLI" compress -C "$t" rd.bin -o "rd.$t"
  "$CLI" decompress "rd.$t" -o "rd.$t.out"
  cmp "rd.$t.out" rd.bin
done
for f in "$DATA"/sample.bin.*; do
  "$CLI" decompress "$f" -o - | cmp - "$DATA/sample.bin"
done

step "U-Boot environment"
printf '# test\nbootcmd=run boot\nbootdelay=3\nmulti=a\\\nb\n' > env.txt
"$CLI" mkenv -s 0x4000 -r env.txt -o env.bin
test "$("$CLI" env -n env.bin bootdelay)" = 3
cat env.bin env.bin > env-dump.bin
cp env-dump.bin env-ref.bin
"$CLI" env env-dump.bin -s bootdelay=0 -s added=1
test "$("$CLI" env -n env-dump.bin bootdelay)" = 0
if have mkenvimage && have fw_setenv; then
  mkenvimage -s 0x4000 -r -o env-mk.bin env.txt
  cmp env-mk.bin env.bin
  printf '%s 0x0 0x4000\n%s 0x4000 0x4000\n' "$PWD/env-ref.bin" "$PWD/env-ref.bin" > fw_env.config
  fw_setenv -c fw_env.config bootdelay 0
  fw_setenv -c fw_env.config added 1
  "$CLI" env env-ref.bin --export - > /dev/null
  # one change at a time, as fw_setenv does it
  cp env.bin env-a.bin; cat env-a.bin env-a.bin > env-step.bin
  "$CLI" env env-step.bin -s bootdelay=0
  "$CLI" env env-step.bin -s added=1
  cmp env-step.bin env-ref.bin
  echo "same bytes as mkenvimage and fw_setenv"
fi

echo "itbeditor-cli smoke test passed"
