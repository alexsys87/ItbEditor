Test data for `CompressionTests`. `sample.bin` compressed by the reference tools:

```
gzip -9 -n -c sample.bin > sample.bin.gz
lzma -9 -c sample.bin > sample.bin.lzma                 # xz-utils 5.4, unknown size + end marker
lz4 -9 -c sample.bin > sample.bin.lz4                   # lz4 1.9, frame format
lz4 -l -9 -c sample.bin > sample.bin.legacy.lz4         # legacy format, plus the 4-byte
                                                        # uncompressed size the Linux build appends
zstd -19 -c sample.bin > sample.bin.zst                 # zstd 1.5
bzip2 -9 -c sample.bin > sample.bin.bz2
```
