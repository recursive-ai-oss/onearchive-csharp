# Repository layout and building

| Path | What |
|---|---|
| `src/OneCompress/`, `src/OneArchive/` | the two packages |
| `tests/OneCompress.Tests/`, `tests/OneArchive.Tests/` | unit tests (xUnit v3), including the compiled documentation snippets |
| `smoke/` | NativeAOT and trim smoke apps (full, Zstandard-only, compound-file-only) and a browser-wasm smoke app |
| `bench/` | the bar runner, micro-benchmarks, and `bench/Managed`, the comparison against managed .NET libraries (the only projects that reference comparison packages) |
| `fuzz/` | in-process fuzz driver and targets for every decoder and container parser |
| `tools/` | corpus and reference-tool scripts, table generators, the hash-matrix runner and the bench drivers |
| `docs/` | normative notes on each codec and container; start at [README.md](README.md) |
| `build/ci.sh` | the script CI and developers run |

## Building

Requires the .NET 10 SDK (see `global.json`).

```sh
build/ci.sh              # build, test (Checked configuration), NativeAOT/trim smoke
build/ci.sh wasm         # browser-wasm build and a headless run under Node (needs the wasm-tools workload; `ONEARCHIVE_INSTALL_WORKLOADS=1` lets the script install it)
```

Build output goes outside the source tree: `artifacts/` (ignored by git), or the directory in `ONEARCHIVE_ARTIFACTS`, for example one per git worktree. Configurations are `Debug`, `Release` and `Checked` (optimized, with the internal unchecked accessors bounds-checked; tests and fuzzing run in it). Warnings are errors, and a public member without an XML doc comment fails the build.
