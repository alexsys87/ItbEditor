Test data for `FdtOverlayTests`, made with dtc / fdtoverlay 1.7.0:

```
dtc -@ -I dts -O dtb -o base.dtb base.dts          # likewise overlay.dtbo, second.dtbo, conflict.dtbo
fdtoverlay -i base.dtb -o expected-overlay.dtb overlay.dtbo
fdtoverlay -i base.dtb -o expected-two.dtb overlay.dtbo second.dtbo
fdtoverlay -i base.dtb -o expected-conflict-libfdt-1.7.0.dtb conflict.dtbo
```

`conflict.dtbo` gives a node that already has a phandle in the base a phandle of its own. libfdt 1.7.0
(this fdtoverlay) overwrites the base phandle and breaks the base reference to that node; current libfdt
(U-Boot, ITB Editor) keeps the base phandle and redirects the overlay's references to it.
