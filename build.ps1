# Compila MacDock con el compilador de C# que ya trae Windows (.NET Framework 4.x).
# Uso:  powershell -ExecutionPolicy Bypass -File build.ps1
# Resultado: dist\  (MacDock.exe, Instalar MacDock.exe, Desinstalar MacDock.exe, ajustes.ps1, LEEME.txt, licencia de Inter)
#            descargas\MacDock-Instalador.zip

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root "src"
$build = Join-Path $root "build"
$dist = Join-Path $root "dist"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "No se encontro el compilador de C# de .NET Framework 4 ($csc)." }

New-Item -ItemType Directory -Force $build, $dist | Out-Null

# 1) Clave criptografica de ensamblado .NET (Strong Name RSA 2048 bits, AT_SIGNATURE = 2)
$snk = Join-Path $src "MacDock.snk"
if (-not (Test-Path $snk)) {
    $cp = New-Object System.Security.Cryptography.CspParameters
    $cp.KeyNumber = 2
    $csp = New-Object System.Security.Cryptography.RSACryptoServiceProvider(2048, $cp)
    [IO.File]::WriteAllBytes($snk, $csp.ExportCspBlob($true))
}

$cs = "Native.cs", "Dock.cs", "Setup.cs", "Saver.cs", "Stack.cs", "MenuBar.cs", "Connectivity.cs", "Ui.cs", "FileOps.cs", "QuickLook.cs", "Spotlight.cs", "Finder.cs", "MacButtons.cs", "ShellMenu.cs", "Peripherals.cs", "Features.cs", "Prefs.cs", "Updater.cs" | ForEach-Object { Join-Path $src $_ }

# Nota de seguridad: NO incrustar ajustes.ps1 como recurso binario dentro del .exe.
$res = @(
    "/resource:$src\fonts\Inter-Regular.ttf,Inter-Regular.ttf",
    "/resource:$src\fonts\Inter-Medium.ttf,Inter-Medium.ttf",
    "/resource:$src\fonts\Inter-SemiBold.ttf,Inter-SemiBold.ttf",
    "/resource:$src\fonts\OFL.txt,OFL.txt")
$out = Join-Path $build "MacDock.exe"
$wpfDir = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\WPF"
$baseArgs = @("/nologo", "/target:winexe", "/platform:x64", "/optimize+", "/win32icon:$src\dock.ico", "/win32manifest:$src\app.manifest") + $res +
            @("/out:$out", "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll", "/r:System.Data.dll", "/r:System.Core.dll", "/r:Microsoft.CSharp.dll", "/r:System.IO.Compression.dll", "/r:System.IO.Compression.FileSystem.dll",
              "/r:$wpfDir\UIAutomationClient.dll", "/r:$wpfDir\UIAutomationTypes.dll")

$argsWithKey = $baseArgs + @("/keyfile:$snk") + $cs
& $csc @argsWithKey 2>$null
if ($LASTEXITCODE -ne 0) {
    $argsNoKey = $baseArgs + $cs
    & $csc @argsNoKey
    if ($LASTEXITCODE -ne 0) { throw "La compilacion fallo." }
} else {
    Write-Host "Ensamblado firmado con Strong-Name RSA-2048 ($snk)" -ForegroundColor Cyan
}

# 2) Firma digital Authenticode SHA-256 (Solo si existe un certificado de firma de codigo verificado en el sistema;
#    no usar certificados autofirmados para evitar la etiqueta 'invalid-signature' en VirusTotal).
try {
    $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue | Where-Object { $_.Issuer -ne $_.Subject -and $_.NotAfter -gt (Get-Date) } | Select-Object -First 1
    if ($cert) {
        $sig = Set-AuthenticodeSignature -FilePath $out -Certificate $cert -TimestampServer "http://timestamp.digicert.com" -HashAlgorithm SHA256
        if ($sig.Status -eq "Valid") {
            Write-Host "Ejecutable firmado digitalmente con certificado verificado ($($cert.Subject))" -ForegroundColor Cyan
        }
    }
} catch { }

Copy-Item $out (Join-Path $dist "MacDock.exe") -Force
Copy-Item $out (Join-Path $dist "Instalar MacDock.exe") -Force
Copy-Item $out (Join-Path $dist "Desinstalar MacDock.exe") -Force
Copy-Item (Join-Path $src "ajustes.ps1") (Join-Path $dist "ajustes.ps1") -Force
Copy-Item (Join-Path $src "LEEME.txt") $dist -Force
Copy-Item (Join-Path $src "fonts\OFL.txt") (Join-Path $dist "Inter-licencia-OFL.txt") -Force

$zipDir = Join-Path $root "descargas"; New-Item -ItemType Directory -Force $zipDir | Out-Null
$zip = Join-Path $zipDir "MacDock-Instalador.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $dist "*") -DestinationPath $zip
# Huella SHA-256 del instalador (MacDock la verifica antes de instalar una actualizacion)
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$zip.sha256" -Value "$hash  MacDock-Instalador.zip" -Encoding Ascii
Write-Host "Listo: $zip" -ForegroundColor Green
