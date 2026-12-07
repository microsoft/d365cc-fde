# Combines a DER certificate (.cer) and a PEM private key (.pem) into a PFX file.
# Must be run with PowerShell 7+ (pwsh).
#
# Usage:
#   .\create-pfx.ps1
#   .\create-pfx.ps1 -CertFile "path\to\cert.cer" -KeyFile "path\to\key.pem" -PfxFile "path\to\out.pfx"

param(
    [Parameter(Mandatory)][string]$CertFile,   # Path to the DER certificate (.cer)
    [Parameter(Mandatory)][string]$KeyFile,    # Path to the PEM private key (.pem)
    [string]$PfxFile = "connector.pfx"         # Output PFX file path
)

$cert        = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
                   [System.IO.File]::ReadAllBytes($CertFile))
$rsa         = [System.Security.Cryptography.RSA]::Create()
$rsa.ImportFromPem([System.IO.File]::ReadAllText($KeyFile))
$certWithKey = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::CopyWithPrivateKey($cert, $rsa)
$pfxBytes    = $certWithKey.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx)
[System.IO.File]::WriteAllBytes($PfxFile, $pfxBytes)
Write-Host "Done: $PfxFile"
