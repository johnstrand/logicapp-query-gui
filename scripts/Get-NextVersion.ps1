[CmdletBinding()]
param(
    [string]$PropsPath = "Directory.Build.props",
    [string]$VersionOverride = "",
    [string[]]$ExistingTags = $null,
    [string]$FloorVersion = ""
)

$ErrorActionPreference = "Stop"

function Compare-VersionTuple {
    param(
        [int[]]$A,
        [int[]]$B
    )
    for ($i = 0; $i -lt 3; $i++) {
        if ($A[$i] -gt $B[$i]) { return 1 }
        if ($A[$i] -lt $B[$i]) { return -1 }
    }
    return 0
}

if ($PSBoundParameters.ContainsKey("ExistingTags")) {
    $rawTags = @($ExistingTags)
}
else {
    $rawTags = @(git tag -l "v*" 2>$null)
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to list git tags."
    }
}

$tags = @(
    $rawTags |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { $_.Trim() }
)

if (-not [string]::IsNullOrWhiteSpace($VersionOverride)) {
    $override = $VersionOverride.Trim()
    if ($override.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
        $override = $override.Substring(1)
    }
    if ($override -notmatch '^\d+\.\d+\.\d+$') {
        throw "Invalid VersionOverride '$VersionOverride'. Expected Major.Minor.Patch (e.g. 2.0.0)."
    }

    $candidateTag = "v$override"
    if ($tags -contains $candidateTag) {
        throw "Tag $candidateTag already exists."
    }

    Write-Output $override
    exit 0
}

if ([string]::IsNullOrWhiteSpace($FloorVersion)) {
    if (-not (Test-Path -LiteralPath $PropsPath)) {
        throw "Props file '$PropsPath' not found."
    }
    [xml]$props = Get-Content -LiteralPath $PropsPath
    $FloorVersion = ($props.Project.PropertyGroup.VersionPrefix | Select-Object -First 1)
    if ($null -ne $FloorVersion) {
        $FloorVersion = $FloorVersion.Trim()
    }
}
else {
    $FloorVersion = $FloorVersion.Trim()
}

if ($FloorVersion -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    throw "Invalid FloorVersion '$FloorVersion'. Expected Major.Minor.Patch."
}

$floorTuple = @([int]$Matches[1], [int]$Matches[2], [int]$Matches[3])

$maxTuple = $null
foreach ($t in $tags) {
    if ($t -match '^v(\d+)\.(\d+)\.(\d+)$') {
        $tuple = @([int]$Matches[1], [int]$Matches[2], [int]$Matches[3])
        if ($null -eq $maxTuple -or (Compare-VersionTuple -A $tuple -B $maxTuple) -gt 0) {
            $maxTuple = $tuple
        }
    }
}

if ($null -eq $maxTuple) {
    Write-Output "$($floorTuple[0]).$($floorTuple[1]).$($floorTuple[2])"
    exit 0
}

if ($maxTuple[1] -ge 9) {
    $nextTuple = @(($maxTuple[0] + 1), 0, 0)
}
else {
    $nextTuple = @($maxTuple[0], ($maxTuple[1] + 1), 0)
}

if ((Compare-VersionTuple -A $floorTuple -B $nextTuple) -gt 0) {
    Write-Output "$($floorTuple[0]).$($floorTuple[1]).$($floorTuple[2])"
}
else {
    Write-Output "$($nextTuple[0]).$($nextTuple[1]).$($nextTuple[2])"
}
