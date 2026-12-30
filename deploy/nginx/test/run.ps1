# 在 Windows 測試機一次跑完 nginx 樣板的檢查，約 30 秒。全部通過時結束碼 0。
# 1. 只開 webhook 時不需要 ca-bundle.pem   2. cli.js 63 條與 expected.txt 逐行相同   3. cli-via-proxy.js 6 條
# 需要 node、nginx.exe，以及 make-certs.sh 的輸出。只在 -Work 底下建檔，只停自己啟動的程式。
# 用法：powershell -ExecutionPolicy Bypass -File run.ps1 -Nginx C:\nginx\nginx.exe -Certs C:\t\certs-out -Work C:\t\work -ViewerIp <本機 IP>
param([Parameter(Mandatory)]$Nginx, [Parameter(Mandatory)]$Certs, [Parameter(Mandatory)]$Work, [Parameter(Mandatory)]$ViewerIp)
$node = (Get-Command node).Source; $fail = 0; $pids = @()
function Report($ok, $name) { if ($ok) { "ok   $name" } else { $script:fail++; "FAIL $name" } }
function Start-Bg($cmd, $dir) { $script:pids += (Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd; CurrentDirectory = $dir }).ProcessId }
function New-Site($name, $port, $layers) {
    $d = Join-Path $Work $name; if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    'logs', 'temp', 'html' | ForEach-Object { New-Item -ItemType Directory "$d\$_" -Force | Out-Null }
    Copy-Item "$PSScriptRoot\..\conf" "$d\conf" -Recurse; Copy-Item "$Certs\certs", "$Certs\chain" $d -Recurse; Copy-Item "$PSScriptRoot\*.js" $d
    $x = [IO.File]::ReadAllText("$d\conf\ms\site.conf.example").Replace('C:/ms-nginx/', $d.Replace('\', '/') + '/').Replace('192.0.2.53', '127.0.0.1').
        Replace('http://192.0.2.10"', 'http://127.0.0.1:9101"').Replace('http://192.0.2.20"', 'http://127.0.0.1:9102"').Replace('https://edgeproxy.example.internal', 'https://up.test:9443').
        Replace('192.0.2.10/32', '127.0.0.1/32').Replace('192.0.2.0/24', "$ViewerIp/32").Replace('443 ssl', "$port ssl")
    foreach ($l in $layers) { $x = $x.Replace("#include ms/$l.conf", "include ms/$l.conf") }
    [IO.File]::WriteAllText("$d\conf\ms\site.conf", $x)
    [IO.File]::WriteAllText("$d\conf\nginx.conf", [IO.File]::ReadAllText("$d\conf\nginx.conf").Replace('443 ssl', "$port ssl"))
    $d
}
function Test-Conf($d) { cmd /c "`"$Nginx`" -t -p $($d.Replace('\', '/'))/ 2>nul"; $LASTEXITCODE -eq 0 }
$min = New-Site min 8448 @(); Remove-Item "$min\certs\ca-bundle.pem"
Report (Test-Conf $min) '只開 webhook 時不需要 ca-bundle.pem'
$all = New-Site all 8446 'line-direct', 'viewer'; $via = New-Site via 8447 'line-via-proxy'
Add-Content "$via\certs\ca-bundle.pem" ("`n" + [IO.File]::ReadAllText("$via\chain\root.pem"))
try {
    Start-Bg "`"$node`" fake.js" $all
    foreach ($d in $all, $via) { Report (Test-Conf $d) "語法檢查 $(Split-Path $d -Leaf)"; Start-Bg "`"$Nginx`" -p $($d.Replace('\', '/'))/" $d }
    Start-Sleep 2; $env:VIEWER_IP = $ViewerIp
    $env:PORT = '8447'; Set-Location $via; cmd /c 'node cli-via-proxy.js > out.txt 2>&1'; Report ($LASTEXITCODE -eq 0) '經 EdgeProxy 的對外請求 6 條'
    $env:PORT = '8446'; Set-Location $all; cmd /c 'node cli.js > out.txt 2>&1'
    $read = { param($p) @([IO.File]::ReadAllText($p).Replace($ViewerIp, '<VIEWER_IP>') -split "`r?`n" | Where-Object { $_ }) }
    $got = & $read "$all\out.txt"; $want = & $read "$PSScriptRoot\expected.txt"; $diff = Compare-Object $want $got -SyncWindow 0
    Report (-not $diff -and $got.Count -eq $want.Count) "與 expected.txt 逐行相同（$(@($got -match ' => ').Count) 條）"; $diff | Select-Object -First 10 | Format-Table -AutoSize
} finally {
    foreach ($d in $all, $via) { cmd /c "`"$Nginx`" -p $($d.Replace('\', '/'))/ -s quit 2>nul" }
    Start-Sleep 1; $pids | ForEach-Object { Stop-Process -Id $_ -Force -ErrorAction SilentlyContinue }
}
exit $fail
