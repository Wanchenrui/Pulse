#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Build,
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Notes,
    [switch]$SignRelease
)
# With no switch, make a test-only feed with a disposable key. The production
# client contains one fixed verification key and refuses these fixtures.
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$buildPath=(Resolve-Path -LiteralPath $Build).Path
$dest=[IO.Path]::GetFullPath($Destination)
if(Test-Path -LiteralPath $dest){ throw "Use a new, empty output path." }
if($Notes.Length -gt 4096){throw 'Shorten the release notes.'}
$bin=Get-Item -LiteralPath "$buildPath\Pulse.exe"
$version=$bin.VersionInfo.FileVersion -replace '^(\d+\.\d+\.\d+)\.0$','$1'
$project=([xml](Get-Content -LiteralPath "$root\Pulse.csproj" -Raw)).Project.PropertyGroup.Version
if($version -ne $project -or (Test-Path -LiteralPath "$buildPath\Pulse.dll")){throw 'Expected a single native x64 publish matching the project version.'}
$files=@('Pulse.exe','themes/obsidian-glass.json','themes/porcelain-light.json','themes/tactical-oled.json','README.md')
$payloads=@{}
foreach($name in $files){
    $path=if($name -eq 'README.md'){Join-Path $root $name}else{Join-Path $buildPath $name}
    $item=Get-Item -LiteralPath $path
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Expected regular release inputs.'}
    $payloads[$name]=$item.FullName
}
$cng=$null
$signer=$null
try {
    if($SignRelease){
        if(!(Test-Path -LiteralPath "$buildPath\test-data\selftest.txt")){throw 'Run the release self-test first.'}
        $report=Get-Content -LiteralPath "$buildPath\test-data\selftest.txt"
        if($report.Count -lt 100 -or ($report | Where-Object {$_ -notlike 'PASS *'})){throw 'Release self-test is incomplete.'}
        $cng=[Security.Cryptography.CngKey]::Open('Wanchenrui.Pulse.Release.v1',[Security.Cryptography.CngProvider]::MicrosoftSoftwareKeyStorageProvider)
        if($cng.ExportPolicy -ne [Security.Cryptography.CngExportPolicies]::None -or $cng.KeyUsage -ne [Security.Cryptography.CngKeyUsages]::Signing){throw 'Unexpected key policy.'}
        $signer=[Security.Cryptography.ECDsaCng]::new($cng)
        $expected=[regex]::Match((Get-Content -LiteralPath "$root\src\Runtime\UpdateManifest.cs" -Raw),'PublicKey="([^"]+)"').Groups[1].Value
        if([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $expected){throw 'Signing key does not match this client.'}
    }else{
        $signer=[Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    }
    [IO.Directory]::CreateDirectory($dest)|Out-Null
    if(!$SignRelease){[IO.File]::WriteAllBytes("$dest\test-public.der",$signer.ExportSubjectPublicKeyInfo())}
    $archive="Pulse-v$version-win-x64.zip"
    $file=Join-Path $dest $archive
    $zip=[IO.Compression.ZipFile]::Open($file,[IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach($name in $files){
            $entry=$zip.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $entry.ExternalAttributes=0
            $stream=$entry.Open()
            try{
                $inputFile=[IO.File]::OpenRead($payloads[$name])
                try{$inputFile.CopyTo($stream)}finally{$inputFile.Dispose()}
            }finally{$stream.Dispose()}
        }
    }finally{$zip.Dispose()}
    $size=(Get-Item -LiteralPath $file).Length
    if($size -gt 64MB){throw 'Update package exceeds the client size cap.'}
    $hash=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    $manifest=[ordered]@{schema=1;version=$version;archive=$archive;size=$size;sha256=$hash;notes=$Notes}
    $bytes=[Text.Encoding]::UTF8.GetBytes(($manifest|ConvertTo-Json -Compress))
    $fmt=[Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation
    $sig=$signer.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,$fmt)
    if(!$signer.VerifyData($bytes,$sig,[Security.Cryptography.HashAlgorithmName]::SHA256,$fmt)){throw 'Local signature check failed.'}
    $envelope=[ordered]@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($sig)}
    [IO.File]::WriteAllText("$dest\Pulse-update.json",($envelope|ConvertTo-Json -Compress))
    $feedHash=(Get-FileHash -LiteralPath "$dest\Pulse-update.json" -Algorithm SHA256).Hash
    [IO.File]::WriteAllLines("$dest\SHA256SUMS.txt",[string[]]@("$hash  $archive","$feedHash  Pulse-update.json"))
    [pscustomobject]@{Official=[bool]$SignRelease;Version=$version;Size=$size;SHA256=$hash;Package=$file}
}finally{
    if($signer){$signer.Dispose()}
    if($cng){$cng.Dispose()}
}
