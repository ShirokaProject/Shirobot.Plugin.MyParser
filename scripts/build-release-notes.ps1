param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [Parameter(Mandatory = $true)][string]$Repository,
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [string]$HostPropsPath = ".shirobot-source/Directory.Build.props",
    [string]$RepoRoot = "."
)

$ErrorActionPreference = "Stop"

if ($Tag -notmatch '^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "Release tag must match vX.Y.Z. Got: $Tag"
}
if ($Repository -notmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
    throw "Repository must match owner/name. Got: $Repository"
}

$root = (Resolve-Path $RepoRoot).Path
$csprojXml = [xml](Get-Content -LiteralPath (Join-Path $root "src/MyParser/Shirobot.Plugin.MyParser.csproj") -Raw -Encoding UTF8)
$pluginVersion = $csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $pluginVersion) {
    throw "Missing Version in src/MyParser/Shirobot.Plugin.MyParser.csproj"
}
if ("v$pluginVersion" -ne $Tag) {
    throw "Plugin version (v$pluginVersion) does not match release tag ($Tag)."
}

$hostPropsFull = if ([System.IO.Path]::IsPathRooted($HostPropsPath)) { $HostPropsPath } else { Join-Path $root $HostPropsPath }
if (-not (Test-Path -LiteralPath $hostPropsFull)) {
    throw "Missing ShiroBot Directory.Build.props at: $hostPropsFull"
}
$hostXml = [xml](Get-Content -LiteralPath $hostPropsFull -Raw -Encoding UTF8)
$hostVersion = $hostXml.Project.PropertyGroup.ShiroBotProductVersion | Where-Object { $_ } | Select-Object -First 1
$sdkAbi = $hostXml.Project.PropertyGroup.ShiroBotSdkAbiVersion | Where-Object { $_ } | Select-Object -First 1
$qqModelAbi = $hostXml.Project.PropertyGroup.ShiroBotQqModelAbiVersion | Where-Object { $_ } | Select-Object -First 1

$changelogPath = Join-Path $root "CHANGELOG.md"
if (-not (Test-Path -LiteralPath $changelogPath)) {
    throw "Missing CHANGELOG.md at: $changelogPath"
}
$changelogText = Get-Content -LiteralPath $changelogPath -Raw -Encoding UTF8
$escapedTag = [regex]::Escape($Tag)
$headingMatch = [regex]::Match($changelogText, "(?m)^##\s+(?:\[$escapedTag\]|$escapedTag)(?:\s.*)?$")
if (-not $headingMatch.Success) {
    throw "CHANGELOG.md does not contain a section for $Tag."
}
$rest = $changelogText.Substring($headingMatch.Index + $headingMatch.Length)
$nextHeading = [regex]::Match($rest, "(?m)^##\s+")
$changelogBody = ($nextHeading.Success ? $rest.Substring(0, $nextHeading.Index) : $rest).Trim()
if (-not $changelogBody) {
    throw "CHANGELOG.md section for $Tag is empty."
}

$packageFull = if ([System.IO.Path]::IsPathRooted($PackagePath)) { $PackagePath } else { Join-Path $root $PackagePath }
if (-not (Test-Path -LiteralPath $packageFull)) {
    throw "Missing release package at: $packageFull"
}
$packageName = [System.IO.Path]::GetFileName($packageFull)
$sha256 = (Get-FileHash -LiteralPath $packageFull -Algorithm SHA256).Hash.ToLowerInvariant()
$downloadUrl = "https://github.com/$Repository/releases/download/$Tag/$packageName"
$changelogUrl = "https://github.com/$Repository/blob/$Tag/CHANGELOG.md"

$abiDetails = @()
if ($sdkAbi) { $abiDetails += "SDK ABI ``$sdkAbi``" }
if ($qqModelAbi) { $abiDetails += "QQ Model ABI ``$qqModelAbi``" }
$abiLine = $abiDetails.Count -gt 0 ? "（$($abiDetails -join ' · ')）" : ""

$hostLine = if ($hostVersion) { "> 推荐宿主版本：**ShiroBot v$hostVersion**$abiLine。" } else { "" }
$notes = @(
    "## 下载与安装"
    ""
    $hostLine
    "> 下载 [``$packageName``]($downloadUrl) 后按 [ShiroBot 插件开发规范](https://docs.shiroka.org/plugin/) 安装或热加载；压缩包仅包含合并后的 ``Shirobot.Plugin.MyParser.dll``。"
    ""
    "### 校验信息"
    "- [``$packageName``]($downloadUrl)（SHA-256: ``$sha256``）"
    ""
    "## 更新日志"
    ""
    $changelogBody
    ""
    "> 完整变更记录见 [``CHANGELOG.md``]($changelogUrl)"
) -join "`n"

$outputFull = if ([System.IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $root $OutputPath }
$outputDir = [System.IO.Path]::GetDirectoryName($outputFull)
if ($outputDir -and -not (Test-Path -LiteralPath $outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}
[System.IO.File]::WriteAllText($outputFull, "$notes`n", [System.Text.UTF8Encoding]::new($false))
Write-Output "Generated release notes for $Tag (host: ShiroBot v$hostVersion) -> $outputFull"
