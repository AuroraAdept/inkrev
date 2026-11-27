# inkdc

inkdc reconstructs editable Ink from compiled story JSON. It uses the official Ink runtime classes to decode the JSON. It handles common Ink v20 expressions, quoted sequences, lists, choices, external declarations and diverts, including thread arguments. Author comments and `INCLUDE` filenames require the original source files.

## Build and run

Use the .NET 8 SDK and an [Ink v1.0.0 checkout](https://github.com/inkle/ink/releases/tag/v1.0.0), which reads and writes Ink v20. From the inkdc repository root, put Ink next to this checkout or pass `-p:InkSourceRoot=/absolute/path/to/ink` when building.

```sh
git clone --depth 1 --branch v1.0.0 https://github.com/inkle/ink.git ../ink
dotnet build inkdc/inkdc.csproj -c Release
dotnet inkdc/bin/Release/net8.0/inkdc.dll story.ink.json > story.ink
```

The CLI writes reconstructed Ink to standard output. On detected unsupported input, it prints a diagnostic to standard error and exits with status 1.

## Test Ink v20

```sh
python3 scripts/test_v20.py --ink-source ../ink --output test-results/ink-v20
```

The test script builds the official `inklecate` compiler from the same release in a temporary directory. It compiles each `.ink` fixture, decompiles through the normal CLI, recompiles the result and compares the parsed JSON. It also reads the checked-in JSON snapshots and checks how the CLI reports an unsupported format version. The hand-authored `handcraftedCursorTrap` snapshot places its assignment inside the evaluation block. The paired Ink source provides the compiler's canonical form for that case.

Use Python 3.10 or later. Omit `--ink-source` to fetch the pinned Ink release for a test run. If the SDK is outside `PATH`, pass `--dotnet /absolute/path/to/dotnet`. The optional output directory must be new and contains `results.json` and the fixtures' input and output files.
