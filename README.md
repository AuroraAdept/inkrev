# inkrev

inkrev reconstructs editable `.ink` source from Ink v20 story JSON. It reads the compiled instructions through the official Ink runtime and writes a single source file with choices, diverts, expressions, lists, sequences and external declarations. The project builds on [yole/inkdc](https://github.com/yole/inkdc).

## Build

Install the .NET 8 SDK and place the official [Ink v1.0.0 source](https://github.com/inkle/ink/releases/tag/v1.0.0) next to this checkout. Run these commands from the `inkrev` repository root.

```sh
git clone --depth 1 --branch v1.0.0 https://github.com/inkle/ink.git ../ink
dotnet build inkrev.sln -c Release
```

Pass `-p:InkSourceRoot=/absolute/path/to/ink` if the Ink checkout is elsewhere.

## Usage

```sh
dotnet inkrev/bin/Release/net8.0/inkrev.dll story.ink.json > recovered.ink
```

inkrev writes the reconstructed source to standard output. If it detects unsupported input, it prints a diagnostic to standard error and exits with status 1.

Compiled JSON omits author comments, `INCLUDE` filenames and some source labels. inkrev assigns replacement labels where necessary. A single-file reconstruction can also omit top-level newline instructions that the compiler added at include boundaries.

## Round-trip tests

```sh
python3 scripts/test_v20.py --ink-source ../ink --output test-results/ink-v20
```

The suite builds the official `inklecate` compiler in a temporary directory. It compiles each fixture, decompiles the JSON with the inkrev CLI, recompiles the result and compares the parsed JSON. It also checks the saved JSON snapshots and rejection of a newer format version. The `handcraftedCursorTrap` snapshot uses the compiler's output from its paired source to normalize the hand-written assignment boundary.

Use Python 3.10 or later. Omit `--ink-source` to fetch the pinned Ink release for a test run. If the SDK is outside `PATH`, pass `--dotnet /absolute/path/to/dotnet`. The optional output directory must be new and contains `results.json` and the fixtures' input and output files.

## License

MIT. See [LICENSE](LICENSE) for the copyright notices.
