# Встановлює PcBot на цей ПК і готує файли для телефона.
#   install.ps1              встановити або оновити
#   install.ps1 -PcOnly      оновити лише програму на ПК, телефон не чіпати
#   install.ps1 -NoVoice     не завантажувати голос (137 МБ), «скажи …» тоді не працюватиме
#   install.ps1 -Uninstall   прибрати все
param(
    [switch]$Uninstall,
    [switch]$PcOnly,
    [switch]$NoVoice,
    [string]$Dest = (Join-Path $env:USERPROFILE 'PcBot'),
    [switch]$FilesOnly   # лише зібрати й розкласти файли, без брандмауера, автозапуску й телефона
)
$ErrorActionPreference = 'Stop'
$port = 8770
$ruleName = 'PcBot (домашня мережа)'
$exe = Join-Path $Dest 'PcBot.exe'
$link = Join-Path ([Environment]::GetFolderPath('Startup')) 'PcBot.lnk'
$utf8 = New-Object Text.UTF8Encoding $false

function Invoke-Admin([string]$code) {
    # Права адміністратора потрібні лише для правила брандмауера.
    $b64 = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
    try { Start-Process powershell.exe -Verb RunAs -Wait -WindowStyle Hidden -ArgumentList "-NoProfile -EncodedCommand $b64" }
    catch { Write-Warning 'Запит Windows на права адміністратора відхилено.' }
}

function Stop-PcBot {
    Get-Process PcBot -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | ForEach-Object {
        Stop-Process -Id $_.Id -Force
        Wait-Process -Id $_.Id -ErrorAction SilentlyContinue
    }
}

# Завантажує файл і перевіряє, що це саме він. Пошкоджене або підмінене не лишаємо.
function Get-Checked([string]$url, [string]$file, [string]$sha256) {
    if ((Test-Path $file) -and (Get-FileHash $file -Algorithm SHA256).Hash -eq $sha256) { return }
    & "$env:WINDIR\System32\curl.exe" --location --fail --progress-bar --output "$file.part" $url
    if ($LASTEXITCODE -ne 0) { throw "не вдалося завантажити $url" }
    if ((Get-FileHash "$file.part" -Algorithm SHA256).Hash -ne $sha256) {
        Remove-Item "$file.part"
        throw "файл не збігається з очікуваним: $url"
    }
    Move-Item "$file.part" $file -Force
}

function Install-Voice {
    $voice = Join-Path $Dest 'voice'
    New-Item -ItemType Directory -Force $voice | Out-Null
    if (-not (Test-Path "$voice\piper\piper.exe")) {
        $zip = Join-Path $voice 'piper.zip'
        Get-Checked 'https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip' $zip 'f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea'
        Expand-Archive $zip $voice -Force
        Remove-Item $zip
    }
    if (-not (Get-ChildItem $voice -Filter *.onnx)) {
        $from = 'https://huggingface.co/rhasspy/piper-voices/resolve/8d2c956a41f53fda9e69322732b123196795ab29/uk/uk_UA/mykyta/high'
        Get-Checked "$from/uk_UA-mykyta-high.onnx.json" "$voice\uk_UA-mykyta-high.onnx.json" 'b5db6b4efb02d4a0e8f128253fd64e82dfa72d1105e9060b0c6fd9610eec6a4f'
        Get-Checked "$from/uk_UA-mykyta-high.onnx" "$voice\uk_UA-mykyta-high.onnx" '081d253cd246d7d4d698c6dd147b74cad498dafd213527887a3a490519138243'
    }
}

if ($Uninstall) {
    Stop-PcBot
    if (Test-Path $link) { Remove-Item $link }
    if (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue) {
        Invoke-Admin "Remove-NetFirewallRule -DisplayName '$ruleName'"
    }
    if (Test-Path "$env:ProgramFiles\PcBot\unlock.dat") {   # збережений PIN або пароль Windows
        Invoke-Admin "Unregister-ScheduledTask -TaskName 'PcBot розблокування' -Confirm:`$false; Remove-Item `"`$env:ProgramFiles\PcBot`" -Recurse -Force"
    }
    Write-Host "PcBot зупинено й прибрано з автозапуску. Папку $Dest можеш видалити сам."
    return
}

Write-Host '== Збираю програму'
New-Item -ItemType Directory -Force $Dest | Out-Null
Stop-PcBot
# Папка встановлення самодостатня: оновити або видалити програму можна прямо з неї.
if ($PSScriptRoot -ne (Resolve-Path $Dest).Path) {
    Copy-Item "$PSScriptRoot\pc", "$PSScriptRoot\phone" $Dest -Recurse -Force
    Copy-Item "$PSScriptRoot\install.ps1", "$PSScriptRoot\install.cmd", "$PSScriptRoot\README.md", "$PSScriptRoot\LICENSE" $Dest -Force
    if (Test-Path "$PSScriptRoot\voice") { Copy-Item "$PSScriptRoot\voice" $Dest -Recurse -Force }
}
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw 'Немає .NET Framework 4.8. Потрібна 64-бітна Windows 10 або 11.' }
$sources = 'PcBot', 'Editor', 'Extras', 'Explorer', 'Exceptions', 'Unlock' | ForEach-Object { "$PSScriptRoot\pc\$_.cs" }
& $csc /nologo /codepage:65001 /utf8output /optimize+ /target:winexe /platform:x64 "/out:$exe" `
    /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Microsoft.CSharp.dll `
    /r:System.Security.dll /r:System.Runtime.dll "/r:$(Split-Path $csc)\System.Runtime.InteropServices.WindowsRuntime.dll" `
    "/r:$env:WINDIR\System32\WinMetadata\Windows.Foundation.winmd" "/r:$env:WINDIR\System32\WinMetadata\Windows.Media.winmd" $sources
if ($LASTEXITCODE -ne 0) { throw 'Програма не зібралася.' }

if (-not $NoVoice -and -not (Test-Path "$Dest\voice\*.onnx")) {
    Write-Host '== Завантажую голос для «скажи …» (137 МБ, один раз)'
    try { Install-Voice }
    catch { Write-Warning "Голос не встановлено: $($_.Exception.Message). Решта працюватиме, а install.ps1 можна запустити ще раз пізніше." }
}

# Свої команди та ключ під час оновлення не чіпаємо.
if (-not (Test-Path "$Dest\commands.json")) { Copy-Item "$PSScriptRoot\pc\commands.json" $Dest }
if (Test-Path "$Dest\config.json") {
    $secret = (Get-Content "$Dest\config.json" -Raw -Encoding UTF8 | ConvertFrom-Json).secret
} else {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $secret = -join ($bytes | ForEach-Object { $_.ToString('x2') })
    $config = [ordered]@{ port = $port; secret = $secret; allow_shell = $true } | ConvertTo-Json
    [IO.File]::WriteAllText("$Dest\config.json", $config, $utf8)
}

Write-Host '== Готую файли для телефона'
$nets = @(Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.Status -eq 'Up' })
$net = $nets | Where-Object { $_.NetAdapter.HardwareInterface } |
    Sort-Object { $_.NetAdapter.PhysicalMediaType -match '802\.11' } | Select-Object -First 1   # кабель важливіший за Wi-Fi
# З увімкненим Hyper-V адресу має віртуальна карта, а не сама мережева.
if (-not $net) { $net = $nets | Where-Object { $_.NetAdapter.InterfaceDescription -like 'Hyper-V*' } | Select-Object -First 1 }
if (-not $net) { throw 'Не бачу домашньої мережі. Перевір кабель і запусти ще раз.' }
$address = $net.IPv4Address | Select-Object -First 1
$ipBytes = [Net.IPAddress]::Parse($address.IPAddress).GetAddressBytes()
for ($i = 0; $i -lt 4; $i++) {
    $hostBits = [Math]::Max(0, [Math]::Min(8, 8 * ($i + 1) - $address.PrefixLength))
    $ipBytes[$i] = $ipBytes[$i] -bor ([Math]::Pow(2, $hostBits) - 1)
}
$phone = [ordered]@{
    ip = $address.IPAddress; port = $port; mac = $net.NetAdapter.MacAddress.Replace('-', ':')
    broadcast = $ipBytes -join '.'; prefix = [int]$address.PrefixLength; secret = $secret
} | ConvertTo-Json
[IO.File]::WriteAllText("$Dest\phone\pc.json", $phone, $utf8)
Write-Host "   ПК: $($address.IPAddress), $($net.NetAdapter.MacAddress)"

if ($net.NetAdapter.PhysicalMediaType -match '802\.11') {
    Write-Warning 'ПК у мережі через Wi-Fi. Керувати ним можна, а от будити його з телефона, найімовірніше, не вийде: для цього потрібен кабель до роутера.'
} else {
    try {
        $wol = Get-NetAdapterAdvancedProperty -Name $net.NetAdapter.Name -RegistryKeyword '*WakeOnMagicPacket'
        if ($wol -and $wol.RegistryValue -contains '0') {
            Write-Warning 'У мережевої карти вимкнено Wake on Magic Packet, тож телефон не розбудить ПК. Що ввімкнути, написано в README, розділ «Щоб телефон міг будити ПК».'
        }
    } catch { }
}
if ($FilesOnly) { return }

$adb = (Get-Process adb -ErrorAction SilentlyContinue | Select-Object -First 1).Path
if (-not $adb) { $adb = (Get-Command adb -ErrorAction SilentlyContinue).Source }
function Get-Phones {
    if ($adb) { & $adb devices | Select-Object -Skip 1 | Where-Object { $_ -match '^(\S+)\s+device\b' } | ForEach-Object { ($_ -split '\s+')[0] } }
}
$ids = @(Get-Phones)
# Під час оновлення легко не помітити, що телефон саме від'єднано, і тоді на ньому лишився б старий бот.
$known = (Get-Content "$Dest\config.json" -Raw -Encoding UTF8 | ConvertFrom-Json).phone_usb
while (-not $PcOnly -and $adb -and $known -and $ids -notcontains $known) {
    if ((Read-Host "   Телефон не на кабелі, бот на ньому не оновиться. Під'єднай його й натисни Enter, n = без телефона") -match '^[nн]') { break }
    $ids = @(Get-Phones)
}

$copied = $false
if (-not $PcOnly) {
    foreach ($id in $ids) {
        $model = "$(& $adb -s $id shell getprop ro.product.model)".Trim()
        if ((Read-Host "   Скопіювати на телефон $model? Enter = так, n = ні") -match '^[nн]') { continue }
        & $adb -s $id shell mkdir -p /sdcard/Download/pcbot
        & $adb -s $id push "$Dest\phone\." /sdcard/Download/pcbot/
        if ($LASTEXITCODE -eq 0) { $copied = $true }
        if (-not (& $adb -s $id shell ip -4 -o addr show wlan0)) { Write-Warning 'На телефоні немає Wi-Fi. Підключи його до домашньої мережі.' }
    }
}

# Запам'ятовуємо, який саме з під'єднаних телефонів наш, щоб обмінюватися з ним через кабель.
$ours = @($ids | Where-Object { "$(& $adb -s $_ shell 'ls /sdcard/Download/pcbot/bot.py 2>/dev/null')".Trim() })
if ($ours.Count -eq 1) {
    $config = Get-Content "$Dest\config.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $config | Add-Member -NotePropertyName phone_usb -NotePropertyValue $ours[0] -Force
    $config | Add-Member -NotePropertyName adb -NotePropertyValue $adb -Force
    [IO.File]::WriteAllText("$Dest\config.json", ($config | ConvertTo-Json -Depth 5), $utf8)
    Write-Host '== Телефон під''єднано кабелем: обмін ітиме через нього'
}

# Копію для розблокування змінює лише адміністратор, тож оновлюємо її окремо і тільки коли треба. Пароль лишається.
$helper = Join-Path $env:ProgramFiles 'PcBot'
if (Test-Path "$helper\unlock.dat") {
    $version = [regex]::Match([IO.File]::ReadAllText("$PSScriptRoot\pc\Unlock.cs"), 'const int Version = (\d+)').Groups[1].Value
    if ("$(Get-Content "$helper\unlock.version" -ErrorAction SilentlyContinue)".Trim() -ne $version) {
        Write-Host '== Оновлюю розблокування з телефона (Windows попросить підтвердження)'
        $from = $exe.Replace("'", "''")
        Invoke-Admin "Copy-Item '$from' '$helper\PcBot.exe' -Force -ErrorAction Stop; Set-Content '$helper\unlock.version' '$version' -Encoding ascii"
        if ("$(Get-Content "$helper\unlock.version" -ErrorAction SilentlyContinue)".Trim() -ne $version) { Write-Warning 'Розблокування не оновлено. Запусти install.ps1 ще раз і натисни «Так».' }
    }
}

if (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
Write-Host '== Дозволяю доступ із домашньої мережі (Windows попросить підтвердження)'
$q = $exe.Replace("'", "''")
Invoke-Admin @"
Remove-NetFirewallRule -DisplayName '$ruleName' -ErrorAction SilentlyContinue
New-NetFirewallRule -DisplayName '$ruleName' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port -Program '$q' -RemoteAddress LocalSubnet -Profile Any
"@
}
if (-not (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue)) {
    Write-Warning 'Правило брандмауера не створено, телефон не достукається до ПК. Запусти install.ps1 ще раз і натисни «Так».'
}

Write-Host '== Вмикаю автозапуск і запускаю'
$s = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
$s.TargetPath = $exe
$s.WorkingDirectory = $Dest
$s.Description = 'Керування ПК з Telegram'
$s.Save()
Start-Process $exe -WorkingDirectory $Dest
Start-Sleep -Seconds 2
if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { Write-Host '   PcBot працює, значок біля годинника.' }
else { Write-Warning "PcBot не запустився, дивись $Dest\log.txt" }

if ($PcOnly) { Write-Host "`nГотово. Двічі клацни значок PcBot біля годинника, щоб відкрити «Мої команди»."; return }
if (-not $copied) {
    Write-Host "`nТепер скопіюй на телефон вміст папки, що відкрилася: у «Завантаження» (Download) створи папку pcbot і поклади файли туди."
    Start-Process explorer.exe "`"$Dest\phone`""
}
Write-Host "`nГотово. Далі на телефоні в Termux: bash ~/storage/downloads/pcbot/setup.sh"
