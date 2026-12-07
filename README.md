# BagIt.NET

BagIt.NET is a .NET port of [bagit-python](https://github.com/LibraryOfCongress/bagit-python), the Library of Congress reference implementation of the [BagIt](https://datatracker.ietf.org/doc/html/rfc8493) file packaging format. It creates, opens, validates, and updates bags, and it supports the earlier BagIt 0.93–0.97 layouts.

Target framework: **.NET 10** (`net10.0`).

## Install

```powershell
dotnet add package BagIt.NET
```

## Usage

```csharp
using BagIt;

// Turn a directory into a bag in place. Contents move into data/, and manifests and tag files are written.
var bag = Bag.Create(
    @"C:\exports\collection-42",
    bagInfo: new Dictionary<string, string> { ["Contact-Name"] = "Archivist" },
    processes: 4,
    checksums: ["sha256", "sha512"]);

// Open an existing bag.
var existing = new Bag(@"C:\exports\collection-42");

// Full validation: checks structure, Payload-Oxum, completeness, and every checksum.
existing.Validate(processes: 4);

// Faster checks.
existing.Validate(fast: true);             // Payload-Oxum only (count and total size)
existing.Validate(completenessOnly: true); // manifests vs. files on disk, no hashing

// Non-throwing check.
bool ok = existing.IsValid();

// Edit bag-info and persist it.
existing.Info["Contact-Email"] = ["archivist@example.org"];
existing.Save();

// After changing the payload, recalculate manifests and Payload-Oxum.
existing.Save(processes: 4, manifests: true);
```

Validation failures throw `BagValidationException`. Its `Details` property lists each problem as a `ChecksumMismatch`, `FileMissing`, `UnexpectedFile`, or `FileNormalizationConflict`. Structural and parsing problems throw `BagException`.

`logger` parameters accept any `Microsoft.Extensions.Logging.ILogger`.

## Differences from bagit-python

- Payload paths are reported with `/` separators on every platform.
- Checksum lookups compare Unicode-normalized (NFC) names, which avoids false mismatches on macOS.
- Filenames containing a literal `%0A` or `%0D` cannot round-trip, because manifests use the same percent-encoding as bagit-python.
- There is no command-line tool in this package.

## Build and test

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release
```

Or open `BagIt.NET.slnx` in Visual Studio 2026.

## Create the NuGet package

```powershell
dotnet pack src\BagIt\BagIt.csproj -c Release -o artifacts
```

This writes two files to `artifacts\`:

- `BagIt.NET.<version>.nupkg`: the package.
- `BagIt.NET.<version>.snupkg`: symbols for the source-debugging symbol server, produced by `SymbolPackageFormat=snupkg`.

Check the contents before publishing:

```powershell
dotnet nuget locals all --clear   # optional: rule out stale cache entries
Expand-Archive artifacts\BagIt.NET.<version>.nupkg -DestinationPath artifacts\inspect -Force
```

The package should include `lib\net10.0\BagIt.dll`, `lib\net10.0\BagIt.xml`, and `README.md`.

## Publish to NuGet.org

### 1. Get a NuGet account and API key

1. Sign in at <https://www.nuget.org> with a Microsoft account. Verify the email address.
2. Open **User menu → API Keys → Create**.
3. Set **Key Name** to `BagIt.NET publish`, **Expiration** to 365 days, **Select Scopes** to *Push*, and **Select Packages** to `BagIt.NET`. For the first publish, leave the package pattern as `*` and tighten it afterward.
4. Copy the key once. It is shown only once.

### 2. Check that the package ID is free

Open <https://www.nuget.org/packages/BagIt.NET>. If the page does not exist, the ID is available. If it exists and belongs to someone else, change `<PackageId>` in [BagIt.csproj](src/BagIt/BagIt.csproj) before publishing.

### 3. Store the key (do not commit it)

```powershell
$env:NUGET_API_KEY = "<your-key>"   # current session only
```

To keep it across sessions, store it in a user environment variable (`setx NUGET_API_KEY "<your-key>"`). Never put the key in source control.

### 4. Push the package

```powershell
dotnet nuget push artifacts\BagIt.NET.<version>.nupkg `
  --api-key $env:NUGET_API_KEY `
  --source https://api.nuget.org/v3/index.json

dotnet nuget push artifacts\BagIt.NET.<version>.snupkg `
  --api-key $env:NUGET_API_KEY `
  --source https://api.nuget.org/v3/index.json
```

The symbols package is pushed to the symbol server automatically when it is pushed to NuGet.org. If you do not need symbols, skip the second command.

Indexing usually takes a few minutes. The package then appears at `https://www.nuget.org/packages/BagIt.NET/<version>`.

### 5. Verify the release

```powershell
dotnet new console -n NuGetSmokeTest
cd NuGetSmokeTest
dotnet add package BagIt.NET --version <version>
```

### Releasing a new version

1. Update `<Version>` and `<PackageReleaseNotes>` in `src\BagIt\BagIt.csproj`.
2. Run `dotnet test -c Release`.
3. Run `dotnet pack` again and push the new `.nupkg`. NuGet rejects a version that already exists, so bump the version every time.

### Optional: publish from GitHub Actions

Store the key as a repository secret named `NUGET_API_KEY`, then add `.github/workflows/publish.yml`:

```yaml
name: Publish
on:
  push:
    tags: ['v*']
jobs:
  publish:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '10.0.x'
      - run: dotnet test -c Release
      - run: dotnet pack src/BagIt/BagIt.csproj -c Release -o artifacts
      - run: dotnet nuget push "artifacts/*.nupkg" --api-key ${{ secrets.NUGET_API_KEY }} --source https://api.nuget.org/v3/index.json --skip-duplicate
```

## License

MIT. See the license expression in [BagIt.csproj](src/BagIt/BagIt.csproj).

The upstream bagit-python project is released into the public domain under CC0. See that project for its license.

