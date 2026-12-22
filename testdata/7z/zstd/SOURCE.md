# Zstandard 7z vectors

Both archives hold one file, `z.txt`: the sentence "zstd in 7z, a small file. " 40 times.

- `py7zr.7z`: written by py7zr 1.1.4 with its Zstandard filter at level 3 (method ID `04 F7 11 01`).
- `onearchive-1.2.2.7z`: written by `RecursiveAI.OneArchive` 1.2.2 (`SevenZipMethod.Zstd`, method ID `F7 11 01`).
