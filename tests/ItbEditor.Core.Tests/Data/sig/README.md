Test data for `FitSignatureTests`, made with mkimage 2025.10 (u-boot-tools). The keys are test keys
created only for these tests (openssl genpkey / req / ecparam); never use them for anything else.

```
mkimage -f signed.its -k keys -K uboot.dtb -r mkimage-signed.itb     # uboot.dtb started as base.dtb
mkimage -E -f signed.its -k keys mkimage-signed-external.itb
mkimage -f signed.its unsigned.itb                                   # signature nodes without values
# mkimage-resigned.itb: unsigned.itb signed by ITB Editor (signer "mkimage"/"2025.10", timestamp
# 1700000000), then re-signed in place with "mkimage -F -k keys"; its RSA PKCS#1 v1.5 values are
# what mkimage computes over exactly the layout ITB Editor writes
```

All with `SOURCE_DATE_EPOCH=1700000000`. mkimage 2025.10 signs only kernel and fdt by default, so
`conf-rd` (which also references a ramdisk) is valid for older U-Boot only; current U-Boot covers every
image of a configuration.
