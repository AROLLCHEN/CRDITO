[CmdletBinding()]
param(
    [string]$OutputPath = ""
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $workspaceRoot 'src\Lcsc2Ad.Ipc\Config\official-footprint-name-mappings.json'
}

$queries = @(
    '插件', '贴片', '直插', '通孔', '排针', '排母', '接线端子', '连接器',
    '电解电容', '电容', '电阻', '电感', '磁珠', '二极管', '三极管', 'MOS管',
    '晶振', '振荡器', '继电器', '开关', '按键', '保险丝', '电位器', '传感器',
    '蜂鸣器', '麦克风', '喇叭', '变压器', '整流桥', '光耦', '数码管',
    '卡座', '电池座', 'USB母座', 'TYPE-C母座', '网口', '天线座', 'DC电源座',
    '耳机座', '螺丝孔', '安装孔', '定位孔', '测试点', '模块', '散热片',
    '编码器', '电机', '风扇', 'FPC连接器', '弹簧针', '航空插头',
    '卧贴', '立贴', '弯插', '立插', '侧贴', '平贴', '沉板', '交错脚',
    '单排', '双排', '三排', '圆孔', '椭圆孔', '方孔', '卡扣', '定位柱',
    '牛角座', '简牛', '凤凰端子', '船型开关', '拨码开关', '轻触开关',
    '滑动开关', '微动开关', '钽电容', '薄膜电容', '陶瓷电容', '热敏电阻',
    '压敏电阻', '光敏电阻', '自恢复保险丝', '共模电感', '功率电感',
    'HDMI母座', 'SIM卡座', 'TF卡座', 'SD卡座', 'RJ45', 'RJ11', 'SMA', 'BNC',
    'CAP-TH', 'RES-TH', 'DIO-TH', 'LED-TH', 'CONN-TH', 'CONN-SMD',
    'HDR-TH', 'FPC-SMD', 'FFC-SMD', 'USB-C', 'USB-A', 'USB-B', 'DC-IN',
    'AUDIO-TH', 'AUDIO-SMD', 'RELAY-TH', 'BUZ-TH', 'MIC-TH', 'SPK-TH',
    'LED-SEG', 'ANT-TH', 'TESTPOINT', 'PWRM-TH', 'FUSE-TH', 'OPTO-TH',
    'SW-TH', 'SW-SMD', 'KEY-TH', 'KEY-SMD', 'BATT-TH', 'BATT-SMD'
)

foreach ($diameter in @('3', '4', '5', '5.5', '6', '6.3', '8', '9', '10', '12', '12.5', '13', '14', '16', '18', '22', '25', '30')) {
    $queries += "插件,D$($diameter)xL"
    $queries += "插件,D=$($diameter)mm"
}
foreach ($pitch in @('0.4', '0.5', '0.8', '1.0', '1.25', '1.27', '1.5', '2.0', '2.5', '2.54', '3.5', '3.81', '3.96', '5.0', '5.08', '7.5', '7.62', '10')) {
    $queries += "P=$($pitch)mm"
}
$queries = @($queries | Sort-Object -Unique)

function Get-EnglishPackageFromHtml {
    param([string]$Html)

    $match = [regex]::Match(
        $Html,
        '<script type="application/ld\+json">(?<json>\{.*?\})</script>',
        [System.Text.RegularExpressions.RegexOptions]::Singleline)
    if (-not $match.Success) {
        return $null
    }

    try {
        $product = $match.Groups['json'].Value | ConvertFrom-Json
        return [string](
            $product.additionalProperty |
                Where-Object { $_.name -eq 'Package' } |
                Select-Object -First 1 -ExpandProperty value)
    }
    catch {
        return $null
    }
}

function Resolve-EnglishPackages {
    param([array]$ChineseGroups)

    Add-Type -AssemblyName System.Net.Http
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromSeconds(25)
    $client.DefaultRequestHeaders.UserAgent.ParseAdd('CRDITO-footprint-mapping-updater/1.0')
    $resolved = @{}
    $targets = @($ChineseGroups | ForEach-Object {
        [pscustomobject]@{
            Chinese = $_.Name
            Codes = @($_.Group.Code | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Sort-Object -Unique | Select-Object -First 3)
        }
    })

    try {
        for ($attempt = 0; $attempt -lt 3; $attempt++) {
            $pending = @($targets | Where-Object {
                -not $resolved.ContainsKey($_.Chinese) -and $_.Codes.Count -gt $attempt
            })
            for ($offset = 0; $offset -lt $pending.Count; $offset += 8) {
                $last = [Math]::Min($pending.Count - 1, $offset + 7)
                $batch = @($pending[$offset..$last])
                $requests = @($batch | ForEach-Object {
                    [pscustomobject]@{
                        Target = $_
                        Task = $client.GetStringAsync("https://www.lcsc.com/product-detail/$($_.Codes[$attempt]).html")
                    }
                })
                try {
                    [void][System.Threading.Tasks.Task]::WaitAll(
                        [System.Threading.Tasks.Task[]]@($requests.Task),
                        30000)
                }
                catch {
                    # Inspect individually completed tasks below; failed pages use another sample code.
                }

                foreach ($request in $requests) {
                    if ($request.Task.Status -ne [System.Threading.Tasks.TaskStatus]::RanToCompletion) {
                        continue
                    }
                    $package = Get-EnglishPackageFromHtml -Html $request.Task.Result
                    if (-not [string]::IsNullOrWhiteSpace($package) -and $package -notmatch '[\u4e00-\u9fff]') {
                        $resolved[$request.Target.Chinese] = $package.Trim()
                    }
                }
            }
        }
    }
    finally {
        $client.Dispose()
    }

    return $resolved
}

$recordsByKey = @{}
$failedQueries = [System.Collections.Generic.List[string]]::new()
foreach ($query in $queries) {
    try {
        $uri = 'https://pro.lceda.cn/api/szlcsc/eda/product/list?wd=' + [uri]::EscapeDataString($query)
        $response = Invoke-RestMethod -Uri $uri -TimeoutSec 25 -Headers @{ 'User-Agent' = 'CRDITO-footprint-mapping-updater/1.0' }
        foreach ($item in @($response.result)) {
            $chinese = [string]$item.attributes.'Supplier Footprint'
            $english = [string]$item.footprint.display_title
            $code = [string]$item.product_code
            if ($chinese -notmatch '[\u4e00-\u9fff]' -or [string]::IsNullOrWhiteSpace($english)) {
                continue
            }

            $key = "$code`n$chinese`n$english"
            $recordsByKey[$key] = [pscustomobject]@{
                Code = $code
                Chinese = $chinese.Trim()
                English = $english.Trim()
            }
        }
    }
    catch {
        $failedQueries.Add("$query`: $($_.Exception.Message)")
    }
}

$accepted = @{}
$conflicts = [System.Collections.Generic.List[object]]::new()
$groups = @($recordsByKey.Values | Group-Object Chinese)
foreach ($group in $groups) {
    $counts = @($group.Group | Group-Object English | Sort-Object `
        @{ Expression = 'Count'; Descending = $true }, `
        @{ Expression = 'Name'; Ascending = $true })
    if ($counts.Count -eq 0) {
        continue
    }

    $total = ($counts | Measure-Object Count -Sum).Sum
    $winner = $counts[0]
    $confidence = if ($total -gt 0) { [double]$winner.Count / [double]$total } else { 0.0 }
    if ($counts.Count -eq 1 -or ($winner.Count -ge 2 -and $confidence -ge 0.8)) {
        $accepted[$group.Name] = $winner.Name
    }
    else {
        $conflicts.Add([ordered]@{
            chinese = $group.Name
            candidates = @($counts | ForEach-Object { [ordered]@{ english = $_.Name; count = $_.Count } })
        })
    }
}

$englishPackages = Resolve-EnglishPackages -ChineseGroups $groups
foreach ($key in $englishPackages.Keys) {
    $accepted[$key] = $englishPackages[$key]
}

$orderedMappings = [ordered]@{}
foreach ($key in @($accepted.Keys | Sort-Object)) {
    $orderedMappings[$key] = $accepted[$key]
}

$document = [ordered]@{
    schemaVersion = 1
    sources = @(
        'https://pro.lceda.cn/api/szlcsc/eda/product/list',
        'https://www.lcsc.com/product-detail/{LCSC_CODE}.html'
    )
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
    queryCount = $queries.Count
    sampleCount = $recordsByKey.Count
    englishPackageMappingCount = $englishPackages.Count
    acceptedMappingCount = $orderedMappings.Count
    conflictCount = $conflicts.Count
    failedQueries = @($failedQueries)
    mappings = $orderedMappings
    conflicts = @($conflicts)
}

$parent = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $parent | Out-Null
$document | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
Write-Output "Official mappings saved: $OutputPath"
Write-Output "Samples=$($recordsByKey.Count) Accepted=$($orderedMappings.Count) Conflicts=$($conflicts.Count) FailedQueries=$($failedQueries.Count)"
