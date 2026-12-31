# 在 Windows 安裝 nginx 前端

以系統管理員身分開啟 PowerShell，依序貼上。不需要第三方服務工具，使用 Windows 內建的工作排程器。
建議獨立一台主機；nginx 與 IIS 不能共用 443。

## 1. 建立資料夾並收緊權限

從 nginx.org 下載 Windows 版 zip，解壓後讓程式位於 `C:\nginx\nginx.exe`，再執行：

```powershell
$site = 'C:\ms-nginx'
'conf', 'certs', 'logs', 'temp', 'html' | ForEach-Object { New-Item -ItemType Directory "$site\$_" -Force | Out-Null }
foreach ($d in 'C:\nginx', $site) { icacls $d /inheritance:r /grant '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-19:(OI)(CI)RX' | Out-Null }
'logs', 'temp' | ForEach-Object { icacls "$site\$_" /grant '*S-1-5-19:(OI)(CI)M' | Out-Null }
```

後面的工作會用 SYSTEM 身分執行 `nginx.exe`，所以這兩個資料夾只有系統管理員能改。**放私鑰之前就要先做完這一步。**

## 2. 放設定檔與憑證

1. 把 `deploy\nginx\conf` 的內容**複製**到 `C:\ms-nginx\conf`（用移動的話，權限不會套用）。
2. 把 `conf\ms\site.conf.example` 複製成 `conf\ms\site.conf`，依檔內 [1]～[8] 修改。
3. 把憑證複製到 `C:\ms-nginx\certs`：`site-chain.pem`（站台憑證在前、中繼在後）與 `site-key.pem`。
   只拿到 PFX 時，在任何有 OpenSSL 的電腦轉換，會提示輸入 PFX 的密碼。轉出的私鑰沒有密碼保護，轉完就搬進 `certs`，不要留在別處：

   ```
   openssl pkcs12 -in site.pfx -clcerts -nokeys -out leaf.pem
   openssl pkcs12 -in site.pfx -cacerts -nokeys -out mid.pem
   openssl pkcs12 -in site.pfx -nocerts -nodes  -out site-key.pem
   ```

   再把 `leaf.pem` 與 `mid.pem` 依序接成 `site-chain.pem`。舊格式的 PFX 讀不進來時，三個指令都加 `-legacy`。
4. 只有啟用 LINE 對外請求，或後端填 https 時，才需要 `ca-bundle.pem`：從 curl.se 下載公開 CA 清單，內部 CA 接在檔案後面。

檢查設定，看到 `test is successful` 才繼續：

```powershell
cmd /c "C:\nginx\nginx.exe -t -p C:/ms-nginx/ 2>&1"
```

## 3. 建立排程工作並開放防火牆

```powershell
$run = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
$sys = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount
$set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$when = (New-ScheduledTaskTrigger -AtStartup), (New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 1))
Register-ScheduledTask ms-nginx -Principal $run -Settings $set -Trigger $when -Action (New-ScheduledTaskAction -Execute 'C:\nginx\nginx.exe' -Argument '-p C:/ms-nginx/') | Out-Null
foreach ($s in 'reload', 'quit') { Register-ScheduledTask "ms-nginx-$s" -Principal $sys -Action (New-ScheduledTaskAction -Execute 'C:\nginx\nginx.exe' -Argument "-p C:/ms-nginx/ -s $s") | Out-Null }
$clean = 'cd C:\ms-nginx\logs; Get-ChildItem access-*.log | Where-Object LastWriteTime -lt (Get-Date).AddDays(-30) | Remove-Item; if ((Get-Item error.log).Length -gt 50MB) { Move-Item error.log error.old.log -Force; C:\nginx\nginx.exe -p C:/ms-nginx/ -s reopen }'
Register-ScheduledTask ms-nginx-logs -Principal $sys -Trigger (New-ScheduledTaskTrigger -Daily -At '03:30') -Action (New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -Command `"$clean`"") | Out-Null
New-NetFirewallRule -DisplayName 'ms-nginx 443' -Direction Inbound -Protocol TCP -LocalPort 443 -Action Allow | Out-Null
Start-ScheduledTask ms-nginx
```

| 工作 | 作用 |
|---|---|
| `ms-nginx` | 開機啟動；之後每分鐘檢查一次，整個程式不見時會重新啟動 |
| `ms-nginx-reload` | 改設定或換憑證後重新載入 |
| `ms-nginx-quit` | 正常停止 |
| `ms-nginx-logs` | 每天清掉 30 天前的 access log；error.log 超過 50MB 時換新檔，保留一份舊的 |

從**另一台**主機確認。沒有簽章的請求應該得到 `401`，代表一路通到後端：

```powershell
curl.exe -s -o NUL -w "%{http_code}" -X POST -d "{}" https://你的網域/api/line/webhook
```

沒有啟用 `webhook.conf` 時這裡是 `404`，改照 [DEPLOYMENT-GUIDE.md](../../docs/DEPLOYMENT-GUIDE.md#j3-檢視端前加-nginx) 的 J3 確認檢視端。

## 4. 日常操作

**改設定**：先檢查，通過才重新載入，再看 log 有沒有新錯誤。
系統管理員直接下 `nginx -s reload` 會被拒絕，一定要透過排程工作。設定寫壞時舊設定會繼續服務。

```powershell
cmd /c "C:\nginx\nginx.exe -t -p C:/ms-nginx/ 2>&1"
Start-ScheduledTask ms-nginx-reload; Start-Sleep 2; Get-Content C:\ms-nginx\logs\error.log -Tail 5
```

**停止**：要先停用 `ms-nginx`，否則一分鐘內會被重新啟動。
最後一行會清掉殘留的工作行程：主程序曾經異常結束，或有人在排程器按過「結束」時，它會用舊設定繼續服務。

```powershell
Disable-ScheduledTask ms-nginx | Out-Null; Start-ScheduledTask ms-nginx-quit; Start-Sleep 5
Get-Process nginx -ErrorAction SilentlyContinue | Where-Object Path -eq 'C:\nginx\nginx.exe' | Stop-Process -Force
```

**重新啟動**：

```powershell
Enable-ScheduledTask ms-nginx | Out-Null; Start-ScheduledTask ms-nginx
```

**換 nginx 版本**：停止 → 換掉 `C:\nginx` 的內容 → 檢查設定 → 重新啟動。
**更新樣板**：覆蓋 `conf`，不動 `conf\ms\site.conf` 與 `certs`。這兩樣也是唯一需要備份的東西。
**憑證**：到期前換掉 `certs` 裡的兩個檔，再重新載入。

`error.log` 會記下完整網址，包含檢視端的搜尋字串，請當成內部資料處理。

## 5. 看到什麼，代表什麼

| 現象 | 原因 |
|---|---|
| 連不上 | 防火牆沒開，或 nginx 沒啟動 |
| 連上後立刻被關閉 | 網域與 `site.conf` [7] 不符，或直接用 IP 開 |
| `403` | 先看 access log 最後一欄：是 `-` 就是 nginx 擋的，來源不在 `site.conf` [5] 或 [6]；是 `403` 就是後端擋的，看後端的白名單 |
| `404` | 最後一欄是 `-` 時，這一層沒有啟用（[8]）；是 `404` 時，後端位址或子路徑填錯 |
| `502`／`504` | nginx 連不到後端，或後端太慢。看 `error.log` |
| `401` | 前端正常，是後端的簽章檢查擋下的 |

nginx 的 `/healthz` 只代表 nginx 活著。監控後端要直接打後端的 `/healthz` 與 `/healthz/ready`。
