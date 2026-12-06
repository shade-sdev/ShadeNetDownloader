param([string]$Out = (Join-Path $env:TEMP "shadenet-extract-e2e"), [string]$Config = "Release")
# End to end: unpacking a downloaded archive in the real app, as the user sees it. A page on this machine links to an archive that
# takes 7-Zip several seconds to unpack (text packed with PPMd). It is grabbed and downloaded with "Extract archives" and "Open the
# folder when extracting is done" on: while it is unpacked its card says "Extracting" with how far; then it says where its files are,
# and that folder opens in File Explorer (that one window is closed again). A throw-away data folder; nothing reaches the network.
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$exe = Join-Path $root "src\ShadeNetDownloader\bin\$Config\net10.0-windows\ShadeNetDownloader.exe"
$sevenZip = Join-Path $root "tools\7zip\7z.exe"
if (-not (Test-Path $sevenZip)) { throw "7-Zip is missing: pwsh tools/get-tools.ps1 -Tool 7zip" }
New-Item -ItemType Directory $Out -Force | Out-Null
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type @'
using System; using System.Runtime.InteropServices;
public class XE {
 public delegate bool EnumProc(IntPtr h, IntPtr l);
 [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
 [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
 [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
 [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
 [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
 [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hgt, bool repaint);
 [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
 [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
 public static IntPtr ForPid(uint pid){ IntPtr f=IntPtr.Zero; EnumWindows((h,_)=>{ uint x; GetWindowThreadProcessId(h,out x); if(x==pid && IsWindowVisible(h) && GetWindowTextLength(h)>0){ f=h; return false;} return true;}, IntPtr.Zero); return f; }
}
'@
$results = New-Object System.Collections.Generic.List[string]
function Check([bool]$ok, [string]$what) { $results.Add(($(if ($ok) { "PASS" } else { "FAIL" })) + " " + $what); Write-Host ($(if ($ok) { "  PASS " } else { "  FAIL " }) + $what) }
function Shot([IntPtr]$h, [string]$name) {
    [XE]::SetForegroundWindow($h) | Out-Null; Start-Sleep -Milliseconds 300
    $r = New-Object XE+RECT; [XE]::GetWindowRect($h, [ref]$r) | Out-Null
    $bmp = New-Object System.Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
    $g = [System.Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($r.L, $r.T, 0, 0, $bmp.Size)
    $bmp.Save((Join-Path $Out "$name.png")); $g.Dispose(); $bmp.Dispose()
}
$AE = [System.Windows.Automation.AutomationElement]; $TS = [System.Windows.Automation.TreeScope]
function Find($r, $name, $ct) { $c = New-Object System.Windows.Automation.AndCondition((New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)), (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $ct))); $r.FindFirst($TS::Descendants, $c) }
function Named($r, [string]$like) { $r.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.Name -like $like } | Select-Object -First 1 }
$btn = [System.Windows.Automation.ControlType]::Button; $edit = [System.Windows.Automation.ControlType]::Edit; $check = [System.Windows.Automation.ControlType]::CheckBox
function Click($win, $name) { $e = Find $win $name $btn; if (-not $e) { throw "no button $name" }; ($e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke() }
function WaitFor([scriptblock]$what, [int]$seconds = 20) { for ($i = 0; $i -lt $seconds * 10; $i++) { $r = & $what; if ($r) { return $r }; Start-Sleep -Milliseconds 100 }; return $null }

# File Explorer windows showing a folder (by the shell's own list; only the one this test caused is ever closed)
function ExplorerOn([string]$folder) {
    $want = (Resolve-Path $folder).Path.TrimEnd('\')
    foreach ($w in @((New-Object -ComObject Shell.Application).Windows())) {
        try { if ($w.Document.Folder.Self.Path.TrimEnd('\') -ieq $want) { return $w } } catch { }
    }
    return $null
}

$work = Join-Path $env:TEMP ("sn-extract-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
$data = Join-Path $work "data"; $dl = Join-Path $work "dl"; $site = Join-Path $work "site"
New-Item -ItemType Directory $data, $dl, $site | Out-Null
$server = $null; $app = $null; $explorer = $null
try {
    # the archive: 60 MB of text packed with PPMd, which 7-Zip unpacks slowly (several seconds)
    $source = Join-Path $work "src"; New-Item -ItemType Directory $source | Out-Null
    $sb = [Text.StringBuilder]::new(); $r = [Random]::new(2); $w = "alpha", "beta", "gamma", "delta", "omega", "shade", "net", "file", "data", "zip"
    while ($sb.Length -lt 60MB) { [void]$sb.Append($w[$r.Next(10)]).Append(' ').Append($r.Next(100000)).Append("`n") }
    [IO.File]::WriteAllText((Join-Path $source "words.txt"), $sb.ToString()); $sb = $null
    & $sevenZip a -t7z -m0=PPMd -mx9 -bso0 -bsp0 (Join-Path $site "Big words.7z") (Join-Path $source "words.txt") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip could not make the archive" }
    # and one locked with a password
    $secretDir = Join-Path $work "secret-src"; New-Item -ItemType Directory $secretDir | Out-Null
    Set-Content (Join-Path $secretDir "secret.txt") "the secret"
    & $sevenZip a -tzip -pS3cret -bso0 -bsp0 (Join-Path $site "Locked.zip") (Join-Path $secretDir "secret.txt") | Out-Null
    Set-Content (Join-Path $site "index.html") '<html><head><title>Word lists</title></head><body><a href="Big%20words.7z">All the words</a> <a href="Locked.zip">The secret</a></body></html>'

    $serverOut = Join-Path $work "server.txt"
    $server = Start-Process node -ArgumentList (Join-Path $PSScriptRoot "static-server.mjs"), $site -RedirectStandardOutput $serverOut -PassThru -WindowStyle Hidden
    $port = WaitFor { if (Test-Path $serverOut) { $m = Select-String -Path $serverOut -Pattern "READY (\d+)" | Select-Object -First 1; if ($m) { $m.Matches[0].Groups[1].Value } } } 15
    if (-not $port) { throw "the page server did not start" }

    @{ Theme = "Dark"; Engine = @{ DownloadRoot = $dl; UseCategoryFolders = $false; ExtractArchives = $true; OpenFolderAfterExtracting = $true; SevenZipPath = $sevenZip };
       General = @{ ShowTrayIcon = $false; NotifyOnComplete = $false; NotifyOnFailure = $false }; Updates = @{ CheckForUpdates = $false }; Tools = @{ CheckForUpdates = $false } } |
        ConvertTo-Json -Depth 3 | Set-Content (Join-Path $data "settings.json")
    $env:SHADENET_DATA_DIR = $data
    $app = Start-Process $exe -PassThru
    $h = WaitFor { $x = [XE]::ForPid($app.Id); if ($x -ne [IntPtr]::Zero -and (Find $AE::FromHandle($x) "Add download" $btn)) { $x } } 30
    if (-not $h) { throw "the app's window did not come up" }
    [XE]::MoveWindow($h, 40, 30, 1180, 820, $true) | Out-Null; Start-Sleep -Milliseconds 700
    $win = $AE::FromHandle($h); [XE]::SetForegroundWindow($h) | Out-Null

    # the page's archive, through the link grabber
    Click $win "Add download"; Start-Sleep -Milliseconds 900
    ((Find $win "Web address" $edit).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue("http://127.0.0.1:$port/index.html")
    $grab = WaitFor { Find $win "Grab the links on it…" $btn }
    ($grab.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
    $box = WaitFor { Find $win "Big words.7z" $check }
    if (-not $box) { throw "the grabber did not list the archive" }
    ($box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)).Toggle()
    Start-Sleep -Milliseconds 300
    Click $win "Download 1 file"

    # while it is unpacked: "Extracting", with how far
    $chip = WaitFor { Find $win "Extracting" ([System.Windows.Automation.ControlType]::Text) } 60
    Check ($null -ne $chip) "the card says Extracting while the archive is unpacked"
    $first = WaitFor { Named $win "*unpacking into a folder next to it*" } 5
    Check ($null -ne $first) "its details say it is being unpacked next to it"

    # the status bar counts it (from the same refresh that sets the taskbar button's progress, which cannot be read back)
    Check ($null -ne (WaitFor { Named $win "*1 extracting*" } 3)) "the status bar says 1 extracting"

    # the details drawer says it too, with its own percent and time left
    Click $win "Details"
    $drawer = WaitFor { Find $win "unpacked" ([System.Windows.Automation.ControlType]::Text) } 5
    Check ($null -ne $drawer) "the details drawer counts the percent unpacked"
    Check ($null -ne (WaitFor { Named $win "*unpacking with 7-Zip*" } 3)) "the drawer says the archive is being unpacked with 7-Zip"
    $eta = WaitFor { $t = Named $win "time left"; $v = Named $win "* s"; if ($v -and $v.Current.Name -match '^\d+( min)? ?\d* s$') { $v } } 8
    Check ($null -ne $eta) "the drawer shows the unpacking's time left"
    $percents = New-Object System.Collections.Generic.List[int]
    for ($i = 0; $i -lt 40 -and (Find $win "Extracting" ([System.Windows.Automation.ControlType]::Text)); $i++) {
        $p = Named $win "*%"
        if ($p -and $p.Current.Name -match '^(\d+)\s?%$') { $percents.Add([int]$Matches[1]) }
        if ($i -eq 3) { Shot $h "extracting" }
        Start-Sleep -Milliseconds 250
    }
    $moving = @($percents | Sort-Object -Unique)
    Write-Host "    percents seen: $($moving -join ', ')"
    Check ($moving.Count -ge 2 -and ($moving | Where-Object { $_ -gt 0 -and $_ -lt 100 }).Count -ge 1) "the percent moves while it is unpacked"
    Check ((@($percents) -join ',') -eq (@($percents | Sort-Object) -join ',')) "the percent never goes back"

    # done: where its files are, and that folder opens by itself
    $target = Join-Path $dl "Big words"
    $unpacked = WaitFor { (Test-Path (Join-Path $target "words.txt")) -and ((Get-Item (Join-Path $target "words.txt")).Length -eq (Get-Item (Join-Path $source "words.txt")).Length) } 60
    Check ([bool]$unpacked) "the archive was unpacked into a folder named after it"
    $label = WaitFor { Named $win "*Extracted to Big words*" } 15
    Check ($null -ne $label) "then the card says where its files are"
    Check ($null -eq (Find $win "Extracting" ([System.Windows.Automation.ControlType]::Text))) "and it no longer says Extracting"
    $explorer = WaitFor { ExplorerOn $target } 15
    Check ($null -ne $explorer) "that folder opened in File Explorer by itself"
    Shot $h "extracted"
    try { $explorer.Quit() } catch { }; $explorer = $null
    [XE]::SetForegroundWindow($h) | Out-Null

    # an archive locked with a password: when it is found locked, the password is asked for at once
    Click $win "Add download"; Start-Sleep -Milliseconds 900
    ((Find $win "Web address" $edit).GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue("http://127.0.0.1:$port/index.html")
    $grab = WaitFor { Find $win "Grab the links on it…" $btn }
    ($grab.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke()
    $box = WaitFor { Find $win "Locked.zip" $check }
    if (-not $box) { throw "the grabber did not list the locked archive" }
    ($box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)).Toggle()
    Start-Sleep -Milliseconds 300
    Click $win "Download 1 file"
    $asked = WaitFor { Named $win "*Locked.zip*is locked with a password*" } 30
    Check ($null -ne $asked) "the password is asked for as soon as the archive is found locked"
    Shot $h "password"
    $passwordBox = WaitFor { $win.FindAll($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::IsPasswordProperty, $true))) | Select-Object -First 1 } 5
    ($passwordBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue("nope")
    Click $win "Extract"
    $again = WaitFor { Named $win "That password did not open it.*" } 15
    Check ($null -ne $again) "a wrong password says so and asks again"
    $passwordBox = WaitFor { $win.FindAll($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::IsPasswordProperty, $true))) | Select-Object -First 1 } 5
    ($passwordBox.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)).SetValue("S3cret")
    Click $win "Extract"
    $secret = Join-Path $dl "Locked\secret.txt"
    $opened = WaitFor { (Test-Path $secret) -and ((Get-Content $secret -Raw).Trim() -eq "the secret") } 30
    Check ([bool]$opened) "with the right password it is unpacked"
    Check ($null -ne (WaitFor { Named $win "*Extracted to Locked*" } 15)) "and its card says where"
    $explorer = WaitFor { ExplorerOn (Join-Path $dl "Locked") } 15
}
finally {
    if ($explorer) { try { $explorer.Quit() } catch { } }   # (only the window this test opened)
    if ($app -and -not $app.HasExited) { $app.Kill() }
    if ($server -and -not $server.HasExited) { $server.Kill() }
    Start-Sleep -Milliseconds 800
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
$failed = @($results | Where-Object { $_ -like "FAIL*" }).Count
Write-Host "`nextract e2e: $($results.Count - $failed) passed, $failed failed; screenshots in $Out"
exit $(if ($failed -eq 0) { 0 } else { 1 })
