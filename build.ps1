#requires -Version 7.4
param(
    [ValidatePattern('^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}(-local)?$')]
    [string] $Version = '5.0.0-local',
    [string] $OutputDirectory,
    [string] $Revision
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repository = 'Castle.Transactions'
$packages = @('Castle.Facilities.AutoTx','Castle.Services.Transaction')

function Read-PackageCommit($Path, $Id, $ExpectedVersion, $Repo) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $xml = [xml]::new()
        $xml.Load($zip.GetEntry("$Id.nuspec").Open())
        $metadata = $xml.package.metadata
        if ($metadata.id -cne $Id -or $metadata.version -cne $ExpectedVersion -or
            $metadata.repository.url -cne "https://github.com/Liwoj/$Repo" -or
            $metadata.repository.commit -cnotmatch '^[0-9a-f]{40}$') {
            throw "Unexpected metadata in $Path"
        }
        return $metadata.repository.commit
    }
    finally { $zip.Dispose() }
}

if (Test-Path -LiteralPath "$PSScriptRoot/.git") {
    $head = git -C $PSScriptRoot rev-parse HEAD
    if ($Revision -and $Revision -cne $head) { throw 'Revision does not match HEAD.' }
    $Revision = $head
}
if ($Revision -cnotmatch '^[0-9a-f]{40}$') { throw 'For a source archive, specify the full Git commit ID with -Revision.' }
if (!$OutputDirectory) { $OutputDirectory = "$PSScriptRoot/artifacts/packages/$Version-$([guid]::NewGuid())" }
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw "Output already exists: $destination" }

# Isolate test files, intermediate output and the NuGet cache from previous runs.
$work = [IO.Directory]::CreateTempSubdirectory('castle-').FullName
Push-Location $work
try {
    foreach ($item in 'src','buildscripts','docs','*.props','*.targets','*.sln','.editorconfig','nuget.config','README.md','CHANGELOG.md','LICENSE') {
        Copy-Item "$PSScriptRoot/$item" -Destination $work -Recurse
    }
    $solution = "$repository.sln"
    $properties = @("-p:BuildVersion=$Version", "-p:RepositoryCommit=$Revision", "-p:SourceRevisionId=$Revision")
    dotnet restore $solution --configfile "$work/nuget.config" --packages "$work/packages" @properties
    dotnet build $solution -c Release --no-restore @properties
    $targets = ([xml](Get-Content src/Directory.Build.props -Raw)).Project.PropertyGroup.TargetFrameworks
    foreach ($framework in $targets.Split(';')) {
        foreach ($id in $packages) {
            $testProject = "src/$id.Tests/$id.Tests.csproj"
            $report = "$id-$framework.trx"
            dotnet test $testProject -c Release -f $framework --no-build --logger "trx;LogFileName=$report" --results-directory "$work/results" @properties
            $run = ([xml](Get-Content "results/$report" -Raw)).TestRun
            if ([int]$run.ResultSummary.Counters.passed -lt 1) { throw "No passing tests for $id on $framework" }
        }
    }

    dotnet pack $solution -c Release --no-build "-p:PackageOutputPath=$work/out" @properties
    $files = foreach ($id in $packages) {
        foreach ($extension in 'nupkg','snupkg') {
            $name = "$id.$Version.$extension"
            $file = "$work/out/$name"
            if ((Read-PackageCommit $file $id $Version $repository) -cne $Revision) {
                throw "Incorrect repository commit in $name"
            }
            Get-Item -LiteralPath $file
        }
    }
    New-Item -ItemType Directory -Path $destination | Out-Null
    $sums = foreach ($file in $files) {
        Copy-Item -LiteralPath $file.FullName -Destination $destination
        "$((Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($file.Name)"
    }
    [IO.File]::WriteAllText("$destination/SHA256SUMS", ($sums -join "`n") + "`n")
    Write-Host "Packages for $repository $Version ($Revision): $destination"
}
finally {
    Pop-Location
    if ((Split-Path $work -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        (Split-Path $work -Leaf) -like 'castle-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
