# Builds dist\OpenCode-Office-Kit-Setup.exe with the C# compiler that is part of Windows.
# Needs Microsoft Office on this computer (for its interop files). Nothing is downloaded.
$ErrorActionPreference = 'Stop'
$src = Join-Path $PSScriptRoot 'src'
$out = Join-Path $PSScriptRoot 'dist'
# In the temp folder, since the compiler cannot write to long paths.
$tmp = Join-Path ([IO.Path]::GetTempPath()) "ook-$PID"
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

function Find-Interop([string]$Pattern) {
    $file = Get-ChildItem $Pattern -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $file) { throw "Not found: $Pattern. Microsoft Office is needed to build the add-in." }
    $file.FullName
}
function Invoke-Csc {
    & $csc /nologo /optimize+ /warn:4 /nowarn:1701,1702 @args
    if ($LASTEXITCODE -ne 0) { throw 'The C# compiler reported an error.' }
}

if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
$payload = Join-Path $tmp 'payload'
New-Item -ItemType Directory -Force $out, "$payload\office", "$payload\browser\host", "$payload\chat", "$payload\upload-pages\dist" | Out-Null

$web = '/r:System.Web.Extensions.dll'
$office = Find-Interop "$env:WINDIR\assembly\GAC_MSIL\office\15*\OFFICE.DLL"
$ext = Find-Interop "$env:WINDIR\assembly\GAC*\Extensibility\*\extensibility.dll"

# /link puts the interop types inside the add-in, so it does not need these files on other computers.
Invoke-Csc /target:library "/out:$payload\office\OpenCodeOffice.dll" $web /r:Microsoft.CSharp.dll "/link:$office" "/link:$ext" "$src\office\*.cs" "$src\shared\OpenCodeRun.cs"
Invoke-Csc /target:exe "/out:$payload\browser\host\OpenCodeHost.exe" $web "$src\browser\host\OpenCodeHost.cs" "$src\shared\OpenCodeRun.cs"
Invoke-Csc /target:winexe "/out:$payload\chat\OpenCodeChat.exe" $web "$src\chat\OpenCodeChat.cs" "$src\shared\OpenCodeRun.cs"

Copy-Item "$src\office\panel" "$payload\office" -Recurse
Copy-Item "$src\browser\panel", "$src\browser\extension" "$payload\browser" -Recurse
Copy-Item "$src\browser\host\origin.txt" "$payload\browser\host"
Copy-Item "$src\chat\panel" "$payload\chat" -Recurse
Copy-Item "$src\upload-pages\package.json", "$src\upload-pages\THIRD-PARTY-NOTICES.txt" "$payload\upload-pages"
Copy-Item "$src\upload-pages\dist\gui-experimental.cjs" "$payload\upload-pages\dist"

Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($payload, "$tmp\payload.zip")
$built = Join-Path $tmp 'OpenCode-Office-Kit-Setup.exe'
$setup = Join-Path $out 'OpenCode-Office-Kit-Setup.exe'
Invoke-Csc /target:winexe "/out:$built" $web /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll `
    "/win32manifest:$src\setup\setup.manifest" "/resource:$tmp\payload.zip,payload.zip" "$src\setup\*.cs"

Copy-Item $built $setup -Force
Remove-Item $tmp -Recurse -Force
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
"$hash  OpenCode-Office-Kit-Setup.exe" | Set-Content "$setup.sha256" -Encoding ascii
"Built $setup ($([int]((Get-Item $setup).Length / 1KB)) KB)"
"SHA-256 $hash"
