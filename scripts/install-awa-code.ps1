# 【仅限 AwA Code < 0.1.25 旧版回退使用】
# AwA Code 0.1.25 起已原生支持扩展 TextMate 语法与 nativeMain 托管 LSP：直接安装本扩展 VSIX 并在扩展面板
# 「信任并启用」即可原生生效，不需要运行本脚本，也不需要借 cpp 高亮（写 *.shader->cpp 反而会盖掉原生语言归属）。
# 把 MicroShader 接入 AwA Code：写入原生 LSP 配置（awacode.languageServers）与语言归属（files.associations）。
# AwA 编辑器内置语言表没有 shaderlab/hlsl，语法高亮借用内置 cpp 分词器：把着色器扩展名都关联到 cpp，
# 服务端本身会按扩展名忽略真正的 .cpp 等非着色器文档，所以不会误诊其它 C++ 文件。
# AwA 的 CLI 没有 --install-extension，VSIX 需先在扩展面板「... -> 从 VSIX 安装...」安装并信任启用；
# 本脚本随后从 state.json 找到该扩展内置的 UnityShaderLsp.exe，配置 AwA 原生托管它。
[CmdletBinding()]
param(
    # AwA profile 目录；默认 %LOCALAPPDATA%\AwA.Code\profile，与官方 CLI 的 --user-data-dir 参数对应同一层目录。
    [string] $ProfileDir,

    # 要授权的 Unity 工程目录（或其上层公共目录）。AwA 安全策略要求 allowedRoots 非空且覆盖工作区根。
    [string[]] $UnityProject = @(),

    # 显式指定服务端 exe 或其所在目录；缺省优先用已安装 VSIX 内置二进制，再回退仓库 client/vscode/bin。
    [string] $ServerExe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw '请用 pwsh（PowerShell 7 及以上）运行本脚本。'
}

Write-Warning '此脚本仅用于 AwA Code 0.1.25 以下旧版本回退。0.1.25+ 直接安装并信任 VSIX 即可原生生效（ShaderLab 高亮 + 原生托管 LSP），无需运行本脚本；它写入的 *.shader->cpp 关联会盖掉原生高亮。'
$root = Split-Path -Parent $PSScriptRoot
if (-not $ProfileDir) {
    $ProfileDir = Join-Path $env:LOCALAPPDATA 'AwA.Code\profile'
}
$ProfileDir = [IO.Path]::GetFullPath($ProfileDir)
$settingsPath = Join-Path $ProfileDir 'settings.json'
$statePath = Join-Path $ProfileDir 'state.json'
New-Item -ItemType Directory -Path $ProfileDir -Force | Out-Null

# 先剥离注释与尾逗号，保留字符串字面量原样，避免误伤字符串里的 // 或 ,} 内容。
function ConvertFrom-Jsonc {
    param([string] $Text)
    $noComments = [System.Text.StringBuilder]::new()
    $inString = $false
    $escaped = $false
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $ch = $Text[$i]
        if ($inString) {
            [void]$noComments.Append($ch)
            if ($escaped) { $escaped = $false }
            elseif ($ch -eq '\') { $escaped = $true }
            elseif ($ch -eq '"') { $inString = $false }
            continue
        }
        if ($ch -eq '"') { $inString = $true; [void]$noComments.Append($ch); continue }
        if ($ch -eq '/' -and $i + 1 -lt $Text.Length) {
            $next = $Text[$i + 1]
            if ($next -eq '/') {
                while ($i -lt $Text.Length -and $Text[$i] -ne [char]10) { $i++ }
                [void]$noComments.Append([char]10)
                continue
            }
            if ($next -eq '*') {
                $i += 2
                while ($i -lt $Text.Length - 1 -and -not ($Text[$i] -eq '*' -and $Text[$i + 1] -eq '/')) { $i++ }
                $i++
                continue
            }
        }
        [void]$noComments.Append($ch)
    }

    $clean = [System.Text.StringBuilder]::new()
    $plain = [System.Text.StringBuilder]::new()
    function Flush-Plain {
        param($sb, $target)
        $s = $sb.ToString()
        $s = [regex]::Replace($s, ',(\s*[}\]])', '$1')
        [void]$target.Append($s)
        [void]$sb.Clear()
    }
    $inStr = $false
    $esc = $false
    for ($i = 0; $i -lt $noComments.Length; $i++) {
        $ch = $noComments[$i]
        if ($inStr) {
            [void]$clean.Append($ch)
            if ($esc) { $esc = $false }
            elseif ($ch -eq '\') { $esc = $true }
            elseif ($ch -eq '"') { $inStr = $false }
            continue
        }
        if ($ch -eq '"') {
            Flush-Plain $plain $clean
            $inStr = $true
            [void]$clean.Append($ch)
            continue
        }
        [void]$plain.Append($ch)
    }
    Flush-Plain $plain $clean

    $raw = $clean.ToString().Trim()
    if ($raw.Length -eq 0) { return @{} }
    $obj = $raw | ConvertFrom-Json -AsHashtable -Depth 64
    if ($null -eq $obj) { return @{} }
    if ($obj -isnot [System.Collections.IDictionary]) { throw 'settings.json 顶层必须是 JSON 对象。' }
    return $obj
}

function ConvertTo-Hashtable {
    param($Value)
    if ($null -eq $Value) { return @{} }
    if ($Value -is [System.Collections.IDictionary]) { return $Value }
    return ($Value | ConvertTo-Json -Depth 32 -Compress | ConvertFrom-Json -AsHashtable -Depth 32)
}

Write-Host "== 1/4 定位 MicroShader 语言服务端（profile: $ProfileDir）"
$state = $null
if (Test-Path $statePath) {
    $state = Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json
}
$extEntry = $null
if ($null -ne $state -and $null -ne $state.extensions) {
    $extEntry = @($state.extensions | Where-Object { $_.extensionId -eq 'microshader.unity-shader-lsp' }) |
        Sort-Object { [version]$_.version } -Descending | Select-Object -First 1
}

$exe = $null
if ($ServerExe) {
    $candidate = [IO.Path]::GetFullPath($ServerExe)
    if (Test-Path $candidate -PathType Container) { $candidate = Join-Path $candidate 'UnityShaderLsp.exe' }
    $exe = $candidate
} elseif ($null -ne $extEntry) {
    $rel = [string]$extEntry.relativeInstallDirectory
    if ($rel) {
        $installedExe = Join-Path (Join-Path $ProfileDir $rel) 'extension/bin/UnityShaderLsp.exe'
        if (Test-Path $installedExe) { $exe = [IO.Path]::GetFullPath($installedExe) }
    }
}
if (-not $exe) {
    $devExe = Join-Path $root 'client/vscode/bin/UnityShaderLsp.exe'
    if (Test-Path $devExe) {
        $exe = [IO.Path]::GetFullPath($devExe)
        Write-Warning "未在 profile 中找到已安装的 MicroShader VSIX 二进制，暂用仓库构建产物：$exe。安装 VSIX 后建议重跑本脚本切换为包内路径。"
    } else {
        throw "找不到 UnityShaderLsp.exe。请先安装 VSIX，或用 -ServerExe 指定服务端路径。"
    }
}
if (-not (Test-Path $exe -PathType Leaf)) { throw "服务端 exe 不存在：$exe" }
if (-not (Test-Path (Join-Path (Split-Path -Parent $exe) 'dxcompiler.dll') -PathType Leaf)) {
    throw "服务端同目录缺少 dxcompiler.dll：$(Split-Path -Parent $exe)"
}
Write-Host "   服务端: $exe"

Write-Host '== 2/4 读取 settings.json（支持 JSONC）'
$settings = @{}
if (Test-Path $settingsPath) {
    $text = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8
    $settings = ConvertFrom-Jsonc $text
}

Write-Host '== 3/4 合并 files.associations 与 awacode.languageServers'
$assoc = ConvertTo-Hashtable $settings['files.associations']
foreach ($kv in @(
    @{ k = '*.shader'; v = 'cpp' },
    @{ k = '*.compute'; v = 'cpp' },
    @{ k = '*.glslinc'; v = 'cpp' },
    @{ k = '*.shaderinc'; v = 'cpp' },
    @{ k = '*.hlsl'; v = 'cpp' },
    @{ k = '*.cginc'; v = 'cpp' },
    @{ k = '*.hlsli'; v = 'cpp' }
)) {
    $old = $assoc[$kv.k]
    if ($null -ne $old -and [string]$old -ne $kv.v) {
        Write-Host "   覆盖原关联 $($kv.k): $old -> $($kv.v)"
    }
    $assoc[$kv.k] = $kv.v
}
$settings['files.associations'] = $assoc

$rawServers = $settings['awacode.languageServers']
$serverList = New-Object System.Collections.Generic.List[object]
$existingAwaEntry = $null
if ($rawServers -is [System.Collections.IEnumerable] -and $rawServers -isnot [string] -and $rawServers -isnot [System.Collections.IDictionary]) {
    foreach ($item in $rawServers) {
        $h = ConvertTo-Hashtable $item
        if ([string]$h['id'] -ieq 'microshader') { $existingAwaEntry = $h; continue }
        $serverList.Add($h)
    }
} elseif ($rawServers -is [System.Collections.IDictionary]) {
    foreach ($key in $rawServers.Keys) {
        if ($key -ieq 'microshader') { $existingAwaEntry = ConvertTo-Hashtable $rawServers[$key]; continue }
        $serverList.Add((ConvertTo-Hashtable $rawServers[$key]))
    }
}

$allowed = New-Object System.Collections.Generic.HashSet[string]([StringComparer]::OrdinalIgnoreCase)
if ($null -ne $existingAwaEntry -and $existingAwaEntry['allowedRoots'] -is [System.Collections.IEnumerable] -and $existingAwaEntry['allowedRoots'] -isnot [string]) {
    foreach ($r in $existingAwaEntry['allowedRoots']) { [void]$allowed.Add([IO.Path]::GetFullPath([string]$r)) }
}
foreach ($p in $UnityProject) {
    if ([string]::IsNullOrWhiteSpace($p)) { continue }
    $full = [IO.Path]::GetFullPath($p)
    if (-not (Test-Path $full -PathType Container)) { throw "授权的目录不存在：$full" }
    [void]$allowed.Add($full)
}
if ($allowed.Count -eq 0) {
    throw '缺少 allowedRoots。AwA 原生 LSP 安全策略要求显式授权目录，请用 -UnityProject 指定至少一个 Unity 工程目录（或其上层公共目录）。'
}

$argsList = New-Object System.Collections.Generic.List[string]
# 若 settings.json 里已配过 microshader.* 扁平键，同步翻译成服务端命令行参数，保持两份设置口径一致。
$braceStyle = $settings['microshader.braceStyle']
if ($braceStyle -in @('auto', 'allman', 'kr')) { $argsList.Add('--brace-style'); $argsList.Add([string]$braceStyle) }
$perfMap = @(
    @{ key = 'microshader.analysisDebounceMs'; arg = '--debounce' },
    @{ key = 'microshader.maxCompileThreads'; arg = '--max-compile-threads' },
    @{ key = 'microshader.syncIncludeFallbackFiles'; arg = '--sync-include-fallback' }
)
foreach ($m in $perfMap) {
    $v = $settings[$m.key]
    if ($null -ne $v -and [string]$v -match '^-?\d+$') {
        $argsList.Add($m.arg)
        $argsList.Add([string]([int]$v))
    }
}

$serverList.Add(@{
    id = 'microshader'
    languages = @('cpp')
    command = $exe
    args = $argsList.ToArray()
    allowedRoots = @($allowed | Sort-Object)
    enabled = $true
})
$settings['awacode.languageServers'] = $serverList.ToArray()

Write-Host '== 4/4 备份并写入 settings.json'
if (Test-Path $settingsPath) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $backup = Join-Path $ProfileDir "settings.json.$stamp.microshader.bak"
    Copy-Item -LiteralPath $settingsPath -Destination $backup
    Write-Host "   原配置备份: $backup"
}
$json = $settings | ConvertTo-Json -Depth 32
[IO.File]::WriteAllText($settingsPath, $json + [Environment]::NewLine, [System.Text.UTF8Encoding]::new($false))
Write-Host "   已写入: $settingsPath" -ForegroundColor Green

if ($null -eq $extEntry) {
    $distDir = Join-Path $root 'dist'
    $vsix = Get-ChildItem -LiteralPath $distDir -Filter 'microshader-unity-shader-lsp-*.vsix' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    Write-Host ''
    Write-Host '尚未在 AwA 检测到 MicroShader VSIX。原生 LSP 已可启动，但要启用状态栏与 MicroShader 命令，请完成：' -ForegroundColor Yellow
    Write-Host "  1. 打开 AwA Code -> 扩展面板 -> 右上角「更多操作...」->「从 VSIX 安装...」。"
    Write-Host '  2. 输入上面的 .vsix 路径：'
    if ($vsix) { Write-Host "     $($vsix.FullName)" } else { Write-Host '     （先运行 pwsh -File scripts/package-vsix.ps1 打包生成 .vsix）' }
    Write-Host '  3. 安装后点「信任并启用」，再确认工作区已授予信任。'
} elseif (-not $extEntry.isEnabled) {
    Write-Warning '检测到扩展已安装但当前未启用；请在 AwA 扩展面板点「信任并启用」后再重启窗口。'
}

Write-Host ''
Write-Host '生效与自检：重启 AwA Code（或在命令面板执行「语言服务器: 重启语言服务器」），打开任一 .shader：' -ForegroundColor Green
Write-Host '  状态栏语言模式为 C++（高亮借用内置 cpp 分词器），Problems 出现真实 DXC 报错；命令「MicroShader: 诊断当前文件」应显示 awa-native-lsp。'
Write-Host '注意：AwA 原生 LSP 模式下启动参数取 awacode.languageServers.args；改 microshader.* 参数后需重跑本脚本或手动改 args。'
