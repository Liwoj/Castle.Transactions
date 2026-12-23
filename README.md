# Castle.Transactions

**This fork is maintained exclusively for FSTV.** We do not maintain the original project for the wider community, provide external support or accept external issues, feature requests or pull requests.

This repository builds **Castle.Facilities.AutoTx** and **Castle.Services.Transaction** as a pair. It derives from [mahara’s fork](https://github.com/mahara/Castle.Transactions) of the [original Castle project](https://github.com/castleproject-deprecated/Transactions).

## Build and test

Use Windows, PowerShell 7.4+, Git, the .NET Framework 4.8 runtime, the .NET 10 SDK and the .NET 11 SDK (CI uses 11.0.101). Keep the temporary directory on NTFS for the transactional file tests.

```powershell
pwsh ./build.ps1
```

The script restores into an isolated cache, builds Release, runs the standard tests on **net48** and **net10.0**, then packs both targets. [src/Directory.Build.props](src/Directory.Build.props) defines the targets for both libraries and tests. Explicit tests (including distributed transactions) are outside this run. Both Windows command wrappers invoke the same script.

To validate a candidate with NHibernateIntegration, specify the exact version pinned there and pass the new output directory to its build via `-TransactionsPath`.

```powershell
pwsh ./build.ps1 -Version 5.4.3 -OutputDirectory ../tx-candidate
```

## Packages and releases

Local output goes into a fresh directory under `artifacts/packages/` by default. Local builds use `5.0.0-local` unless given `-Version`. They record HEAD as the base commit and may include local edits. When rebuilding a source archive without Git metadata, supply the original full commit ID via `-Revision` and the original version via `-Version`.

Each repository has its own version sequence. To release, push a new `vX.Y.Z` tag on the approved commit. [GitHub Actions](.github/workflows/build.yml) builds and tests that commit, verifies package metadata and publishes the tested `.nupkg` and `.snupkg` files with `SHA256SUMS` on [GitHub Releases](https://github.com/Liwoj/Castle.Transactions/releases). Branch, pull request and manual builds only produce artifacts.

Never move a released tag or replace a published asset. Use a new version for corrections. We do not publish to NuGet.org. FSTV imports approved packages into its local feed separately.

## License

Copyright © 2004–2024 Castle Project. Distributed under the [Apache License 2.0](LICENSE).
