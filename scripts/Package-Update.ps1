#requires -Version 7.0

<#
.SYNOPSIS
Creates the versioned Windows x64 update ZIP and SHA-256 sidecar.

.EXAMPLE
pwsh ./scripts/Package-Update.ps1 -PublishDirectory ./publish -OutputDirectory ./release-assets
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$PublishDirectory,

    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$maximumFileCount = 4096
$maximumTotalSize = 1GB
$maximumManifestSize = 2MB
$maximumZipSize = 512MB
$pathComparison = [StringComparison]::OrdinalIgnoreCase
$reparsePoint = [IO.FileAttributes]::ReparsePoint
$directoryAttribute = [IO.FileAttributes]::Directory

function Assert-NotReparsePoint {
    param([Parameter(Mandatory)][string]$Path)

    $attributes = [IO.File]::GetAttributes($Path)
    if (($attributes -band $reparsePoint) -ne 0) {
        throw "Source reparse points are not allowed: $Path"
    }

    return $attributes
}

function Test-PathWithin {
    param(
        [Parameter(Mandatory)][string]$Candidate,
        [Parameter(Mandatory)][string]$Parent
    )

    $candidatePath = [IO.Path]::GetFullPath($Candidate)
    $parentPath = [IO.Path]::GetFullPath($Parent)
    if ($candidatePath.Equals($parentPath, $pathComparison)) {
        return $true
    }

    $parentPrefix =
        [IO.Path]::TrimEndingDirectorySeparator($parentPath) +
        [IO.Path]::DirectorySeparatorChar
    return $candidatePath.StartsWith($parentPrefix, $pathComparison)
}

function Get-JsonHashtable {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Description
    )

    try {
        $json = [IO.File]::ReadAllText($Path)
        $value = $json | ConvertFrom-Json -AsHashtable
    }
    catch {
        throw "Invalid $Description at '$Path': $($_.Exception.Message)"
    }

    if ($value -isnot [Collections.IDictionary]) {
        throw "Invalid $Description at '$Path': expected a JSON object."
    }

    return $value
}

function Add-PackageFile {
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [Collections.Generic.List[object]]$Files,

        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [Collections.Generic.HashSet[string]]$ArchivePaths,

        [Parameter(Mandatory)][string]$SourcePath,
        [Parameter(Mandatory)][string]$ArchivePath
    )

    $attributes = Assert-NotReparsePoint -Path $SourcePath
    if (($attributes -band $directoryAttribute) -ne 0) {
        throw "Expected a file but found a directory: $SourcePath"
    }

    $normalizedArchivePath = $ArchivePath.Replace("\", "/")
    if (
        [string]::IsNullOrWhiteSpace($normalizedArchivePath) -or
        $normalizedArchivePath.StartsWith("/") -or
        ($normalizedArchivePath.Split([char]"/") -contains "..")
    ) {
        throw "Unsafe package path: $normalizedArchivePath"
    }
    if (-not $ArchivePaths.Add($normalizedArchivePath)) {
        throw "Duplicate package path: $normalizedArchivePath"
    }

    $file = [IO.FileInfo]::new($SourcePath)
    if (-not $file.Exists) {
        throw "Package source file does not exist: $SourcePath"
    }

    $null = $Files.Add([pscustomobject]@{
        SourcePath = $file.FullName
        ArchivePath = $normalizedArchivePath
        Size = [long]$file.Length
    })
}

function Get-PublishFileRequirements {
    param([Parameter(Mandatory)][Collections.IDictionary]$Dependencies)

    $runtimeTarget = $Dependencies["runtimeTarget"]
    if ($runtimeTarget -isnot [Collections.IDictionary]) {
        throw "GgpkColorizer.deps.json has no runtimeTarget object."
    }

    $runtimeTargetName = [string]$runtimeTarget["name"]
    if ($runtimeTargetName -cne ".NETCoreApp,Version=v8.0/win-x64") {
        throw "Expected a self-contained .NET 8 win-x64 publish, got '$runtimeTargetName'."
    }

    $targets = $Dependencies["targets"]
    if (
        $targets -isnot [Collections.IDictionary] -or
        -not $targets.Contains($runtimeTargetName)
    ) {
        throw "GgpkColorizer.deps.json does not contain its win-x64 runtime target."
    }

    $requiredNames = [Collections.Generic.HashSet[string]]::new(
        [StringComparer]::OrdinalIgnoreCase
    )
    $allowedNames = [Collections.Generic.HashSet[string]]::new(
        [StringComparer]::OrdinalIgnoreCase
    )
    foreach ($library in $targets[$runtimeTargetName].Values) {
        if ($library -isnot [Collections.IDictionary]) {
            continue
        }

        foreach ($sectionName in @("runtime", "native")) {
            if (-not $library.Contains($sectionName)) {
                continue
            }

            $assets = $library[$sectionName]
            if ($assets -isnot [Collections.IDictionary]) {
                throw "Invalid '$sectionName' assets in GgpkColorizer.deps.json."
            }

            foreach ($assetPath in $assets.Keys) {
                $fileName = ([string]$assetPath -replace "\\", "/").Split("/")[-1]
                if ([string]::IsNullOrWhiteSpace($fileName)) {
                    throw "Invalid empty asset path in GgpkColorizer.deps.json."
                }
                $null = $requiredNames.Add($fileName)
                $null = $allowedNames.Add($fileName)
            }
        }
    }

    foreach ($applicationFile in @(
        "GgpkColorizer.exe",
        "GgpkColorizer.dll",
        "GgpkColorizer.deps.json",
        "GgpkColorizer.runtimeconfig.json",
        "GgpkColorizer.pdb"
    )) {
        $null = $allowedNames.Add($applicationFile)
    }

    return [pscustomobject]@{
        AllowedNames = $allowedNames
        RequiredNames = $requiredNames
    }
}

function Assert-SelfContainedRuntimeConfig {
    param([Parameter(Mandatory)][Collections.IDictionary]$RuntimeConfig)

    $runtimeOptions = $RuntimeConfig["runtimeOptions"]
    if (
        $runtimeOptions -isnot [Collections.IDictionary] -or
        [string]$runtimeOptions["tfm"] -cne "net8.0"
    ) {
        throw "GgpkColorizer.runtimeconfig.json must target net8.0."
    }

    $includedFrameworks = @($runtimeOptions["includedFrameworks"])
    if ($includedFrameworks.Count -eq 0) {
        throw "The runtime config is not from a self-contained publish."
    }

    $frameworkVersions = @{}
    foreach ($framework in $includedFrameworks) {
        if ($framework -is [Collections.IDictionary]) {
            $frameworkVersions[[string]$framework["name"]] =
                [string]$framework["version"]
        }
    }

    foreach ($requiredFramework in @(
        "Microsoft.NETCore.App",
        "Microsoft.WindowsDesktop.App"
    )) {
        if (
            -not $frameworkVersions.ContainsKey($requiredFramework) -or
            $frameworkVersions[$requiredFramework] -notmatch "^8\."
        ) {
            throw "The runtime config must include $requiredFramework 8.x."
        }
    }
}

function Copy-FileToArchive {
    param(
        [Parameter(Mandatory)][IO.Compression.ZipArchive]$Archive,
        [Parameter(Mandatory)]$File
    )

    $attributes = Assert-NotReparsePoint -Path $File.SourcePath
    if (($attributes -band $directoryAttribute) -ne 0) {
        throw "Package source changed into a directory: $($File.SourcePath)"
    }

    $source = [IO.File]::Open(
        $File.SourcePath,
        [IO.FileMode]::Open,
        [IO.FileAccess]::Read,
        [IO.FileShare]::Read
    )
    try {
        if ($source.Length -ne $File.Size) {
            throw "Package source changed after validation: $($File.SourcePath)"
        }

        $entry = $Archive.CreateEntry(
            $File.ArchivePath,
            [IO.Compression.CompressionLevel]::Optimal
        )
        $destination = $entry.Open()
        $hasher = [Security.Cryptography.IncrementalHash]::CreateHash(
            [Security.Cryptography.HashAlgorithmName]::SHA256
        )
        try {
            $buffer = [byte[]]::new(131072)
            [long]$bytesCopied = 0
            while (($bytesRead = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $hasher.AppendData($buffer, 0, $bytesRead)
                $destination.Write($buffer, 0, $bytesRead)
                $bytesCopied += $bytesRead
            }

            if ($bytesCopied -ne $File.Size) {
                throw "Package source changed while reading: $($File.SourcePath)"
            }

            return [Convert]::ToHexString(
                $hasher.GetHashAndReset()
            ).ToLowerInvariant()
        }
        finally {
            $hasher.Dispose()
            $destination.Dispose()
        }
    }
    finally {
        $source.Dispose()
    }
}

function Get-FileSha256 {
    param([Parameter(Mandatory)][string]$Path)

    $stream = [IO.File]::OpenRead($Path)
    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        return [Convert]::ToHexString(
            $hasher.ComputeHash($stream)
        ).ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
        $stream.Dispose()
    }
}

$publishRoot = [IO.Path]::GetFullPath($PublishDirectory)
if (-not [IO.Directory]::Exists($publishRoot)) {
    throw "PublishDirectory does not exist: $publishRoot"
}
$publishAttributes = Assert-NotReparsePoint -Path $publishRoot
if (($publishAttributes -band $directoryAttribute) -eq 0) {
    throw "PublishDirectory is not a directory: $publishRoot"
}

$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-PathWithin -Candidate $outputRoot -Parent $publishRoot) {
    throw "OutputDirectory must be outside PublishDirectory."
}
$null = [IO.Directory]::CreateDirectory($outputRoot)
$outputAttributes = Assert-NotReparsePoint -Path $outputRoot
if (($outputAttributes -band $directoryAttribute) -eq 0) {
    throw "OutputDirectory is not a directory: $outputRoot"
}

$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$requiredPublishNames = @(
    "GgpkColorizer.exe",
    "GgpkColorizer.dll",
    "GgpkColorizer.deps.json",
    "GgpkColorizer.runtimeconfig.json",
    "coreclr.dll",
    "hostfxr.dll",
    "hostpolicy.dll",
    "System.Windows.Forms.dll"
)
foreach ($requiredName in $requiredPublishNames) {
    $requiredPath = [IO.Path]::Combine($publishRoot, $requiredName)
    if (-not [IO.File]::Exists($requiredPath)) {
        throw "Publish output is missing required file: $requiredName"
    }
    $null = Assert-NotReparsePoint -Path $requiredPath
}

$assemblyPath = [IO.Path]::Combine($publishRoot, "GgpkColorizer.dll")
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($assemblyPath).Version
if (
    $null -eq $assemblyVersion -or
    $assemblyVersion.Build -lt 0 -or
    $assemblyVersion.Revision -gt 0
) {
    throw "GgpkColorizer.dll must have an X.Y.Z.0 assembly version."
}
$version = "{0}.{1}.{2}" -f
    $assemblyVersion.Major,
    $assemblyVersion.Minor,
    $assemblyVersion.Build

$dependenciesPath = [IO.Path]::Combine(
    $publishRoot,
    "GgpkColorizer.deps.json"
)
$dependencies = Get-JsonHashtable `
    -Path $dependenciesPath `
    -Description "dependency manifest"
$publishRequirements = Get-PublishFileRequirements -Dependencies $dependencies
$expectedPublishNames = $publishRequirements.AllowedNames
$requiredDependencyNames = $publishRequirements.RequiredNames

$runtimeConfigPath = [IO.Path]::Combine(
    $publishRoot,
    "GgpkColorizer.runtimeconfig.json"
)
$runtimeConfig = Get-JsonHashtable `
    -Path $runtimeConfigPath `
    -Description "runtime config"
Assert-SelfContainedRuntimeConfig -RuntimeConfig $runtimeConfig

$packageFiles = [Collections.Generic.List[object]]::new()
$archivePaths = [Collections.Generic.HashSet[string]]::new(
    [StringComparer]::OrdinalIgnoreCase
)
$localePattern = "^[a-z]{2,3}(?:-[a-z0-9]{2,8})*$"
$localeOptions =
    [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor
    [Text.RegularExpressions.RegexOptions]::CultureInvariant

foreach ($entryPath in [IO.Directory]::EnumerateFileSystemEntries($publishRoot)) {
    $attributes = Assert-NotReparsePoint -Path $entryPath
    $name = [IO.Path]::GetFileName($entryPath)
    $isDirectory = ($attributes -band $directoryAttribute) -ne 0

    if ($isDirectory) {
        if ($name.Equals("data", $pathComparison)) {
            continue
        }
        if ($name.Equals(".git", $pathComparison)) {
            throw "PublishDirectory contains a forbidden .git directory."
        }
        if (-not [Text.RegularExpressions.Regex]::IsMatch(
            $name,
            $localePattern,
            $localeOptions
        )) {
            throw "Unexpected directory in clean publish output: $name"
        }

        foreach ($localizedPath in [IO.Directory]::EnumerateFileSystemEntries(
            $entryPath
        )) {
            $localizedAttributes = Assert-NotReparsePoint -Path $localizedPath
            if (($localizedAttributes -band $directoryAttribute) -ne 0) {
                throw "Unexpected nested publish directory: $localizedPath"
            }

            $localizedName = [IO.Path]::GetFileName($localizedPath)
            if (-not $localizedName.EndsWith(
                ".resources.dll",
                $pathComparison
            )) {
                throw "Unexpected localized publish file: $localizedPath"
            }

            $assemblyName =
                $localizedName.Substring(
                    0,
                    $localizedName.Length - ".resources.dll".Length
                ) +
                ".dll"
            if (-not $expectedPublishNames.Contains($assemblyName)) {
                throw "Unexpected localized assembly in publish output: $localizedPath"
            }

            Add-PackageFile `
                -Files $packageFiles `
                -ArchivePaths $archivePaths `
                -SourcePath $localizedPath `
                -ArchivePath "$name/$localizedName"
        }
        continue
    }

    if (
        $name.Equals("oo2core.dll", $pathComparison) -or
        $name.Equals("update-manifest.json", $pathComparison)
    ) {
        continue
    }
    if ($name.Equals(".git", $pathComparison)) {
        throw "PublishDirectory contains a forbidden .git file."
    }
    if (-not $expectedPublishNames.Contains($name)) {
        throw "Unexpected file in clean publish output: $name"
    }

    Add-PackageFile `
        -Files $packageFiles `
        -ArchivePaths $archivePaths `
        -SourcePath $entryPath `
        -ArchivePath $name
}

foreach ($requiredDependencyName in $requiredDependencyNames) {
    if (-not $archivePaths.Contains($requiredDependencyName)) {
        throw "Publish output is missing dependency asset: $requiredDependencyName"
    }
}

foreach ($documentName in @("README.md", "LICENSE")) {
    $documentPath = [IO.Path]::Combine($repositoryRoot, $documentName)
    if (-not [IO.File]::Exists($documentPath)) {
        throw "Repository document is missing: $documentName"
    }
    Add-PackageFile `
        -Files $packageFiles `
        -ArchivePaths $archivePaths `
        -SourcePath $documentPath `
        -ArchivePath $documentName
}

$licensesRoot = [IO.Path]::Combine($repositoryRoot, "licenses")
if (-not [IO.Directory]::Exists($licensesRoot)) {
    throw "Repository licenses directory is missing: $licensesRoot"
}
$licensesAttributes = Assert-NotReparsePoint -Path $licensesRoot
if (($licensesAttributes -band $directoryAttribute) -eq 0) {
    throw "Repository licenses path is not a directory: $licensesRoot"
}

$licenseDirectories = [Collections.Generic.Queue[string]]::new()
$licenseDirectories.Enqueue($licensesRoot)
while ($licenseDirectories.Count -gt 0) {
    $licenseDirectory = $licenseDirectories.Dequeue()
    foreach ($licensePath in [IO.Directory]::EnumerateFileSystemEntries(
        $licenseDirectory
    )) {
        $licenseAttributes = Assert-NotReparsePoint -Path $licensePath
        if (($licenseAttributes -band $directoryAttribute) -ne 0) {
            $licenseDirectories.Enqueue($licensePath)
            continue
        }

        $relativeLicensePath = [IO.Path]::GetRelativePath(
            $repositoryRoot,
            $licensePath
        )
        Add-PackageFile `
            -Files $packageFiles `
            -ArchivePaths $archivePaths `
            -SourcePath $licensePath `
            -ArchivePath $relativeLicensePath
    }
}

$orderedFiles = @($packageFiles | Sort-Object ArchivePath)
if ($orderedFiles.Count -gt $maximumFileCount) {
    throw "Package has $($orderedFiles.Count) files; maximum is $maximumFileCount."
}

[long]$totalSize = 0
foreach ($file in $orderedFiles) {
    if ($file.Size -gt ($maximumTotalSize - $totalSize)) {
        throw "Package payload exceeds the 1 GiB size limit."
    }
    $totalSize += $file.Size
}

$zipFileName = "PoE-Modifier-Colorizer-$version-win-x64-update.zip"
$zipPath = [IO.Path]::Combine($outputRoot, $zipFileName)
$sidecarPath = "$zipPath.sha256"
foreach ($finalPath in @($zipPath, $sidecarPath)) {
    if ([IO.File]::Exists($finalPath) -or [IO.Directory]::Exists($finalPath)) {
        throw "Output already exists; refusing to overwrite: $finalPath"
    }
}

$temporaryId = [Guid]::NewGuid().ToString("N")
$temporaryZipPath = [IO.Path]::Combine(
    $outputRoot,
    ".$zipFileName.$temporaryId.tmp"
)
$temporarySidecarPath = "$temporaryZipPath.sha256.tmp"
$zipMoved = $false

try {
    $manifestFiles = [Collections.Generic.List[object]]::new()
    $zipStream = [IO.File]::Open(
        $temporaryZipPath,
        [IO.FileMode]::CreateNew,
        [IO.FileAccess]::ReadWrite,
        [IO.FileShare]::None
    )
    try {
        $archive = [IO.Compression.ZipArchive]::new(
            $zipStream,
            [IO.Compression.ZipArchiveMode]::Create,
            $true
        )
        try {
            foreach ($file in $orderedFiles) {
                $sha256 = Copy-FileToArchive -Archive $archive -File $file
                $null = $manifestFiles.Add([ordered]@{
                    Path = $file.ArchivePath
                    Size = [long]$file.Size
                    Sha256 = $sha256
                })
            }

            $manifest = [ordered]@{
                Format = 1
                Version = $version
                Files = @($manifestFiles)
            }
            $manifestJson = $manifest | ConvertTo-Json -Depth 4
            $manifestBytes = [Text.UTF8Encoding]::new($false).GetBytes(
                $manifestJson
            )
            if ($manifestBytes.LongLength -gt $maximumManifestSize) {
                throw "Update manifest exceeds the 2 MiB size limit."
            }
            $manifestEntry = $archive.CreateEntry(
                "update-manifest.json",
                [IO.Compression.CompressionLevel]::Optimal
            )
            $manifestStream = $manifestEntry.Open()
            try {
                $manifestStream.Write(
                    $manifestBytes,
                    0,
                    $manifestBytes.Length
                )
            }
            finally {
                $manifestStream.Dispose()
            }
        }
        finally {
            $archive.Dispose()
        }

        $zipStream.Flush($true)
    }
    finally {
        $zipStream.Dispose()
    }

    $temporaryZipLength = [IO.FileInfo]::new($temporaryZipPath).Length
    if ($temporaryZipLength -gt $maximumZipSize) {
        throw "Update ZIP exceeds the 512 MiB size limit."
    }

    $zipSha256 = Get-FileSha256 -Path $temporaryZipPath
    $sidecarText = "$zipSha256  $zipFileName`n"
    [IO.File]::WriteAllText(
        $temporarySidecarPath,
        $sidecarText,
        [Text.UTF8Encoding]::new($false)
    )

    foreach ($finalPath in @($zipPath, $sidecarPath)) {
        if ([IO.File]::Exists($finalPath) -or [IO.Directory]::Exists($finalPath)) {
            throw "Output appeared during packaging; refusing to overwrite: $finalPath"
        }
    }

    [IO.File]::Move($temporaryZipPath, $zipPath)
    $zipMoved = $true
    [IO.File]::Move($temporarySidecarPath, $sidecarPath)
}
catch {
    if ($zipMoved -and [IO.File]::Exists($zipPath)) {
        [IO.File]::Delete($zipPath)
    }
    if ([IO.File]::Exists($temporaryZipPath)) {
        [IO.File]::Delete($temporaryZipPath)
    }
    if ([IO.File]::Exists($temporarySidecarPath)) {
        [IO.File]::Delete($temporarySidecarPath)
    }
    throw
}

Write-Output $zipPath
Write-Output $sidecarPath
