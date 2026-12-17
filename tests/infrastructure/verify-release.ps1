param([Parameter(Mandatory=$true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$issues = @()
$base = 'Ishanova.Redis.RedisCache'
foreach ($extension in @('nupkg','snupkg')) {
    $file = Join-Path $PackageDirectory "$base.1.0.0.$extension"
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $file).Path)
    try {
        $manifest = $zip.GetEntry("$base.nuspec")
        $reader = [IO.StreamReader]::new($manifest.Open())
        try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ($extension -eq 'nupkg' -and $xml.package.metadata.license.InnerText -ne 'MIT') { $issues += "Incorrect license in $file" }
        $assets = if ($extension -eq 'nupkg') { @('dll','xml') } else { @('pdb') }
        foreach ($target in @('net462','netstandard2.0','net8.0')) {
            foreach ($asset in $assets) {
                $path = "lib/$target/$base.$asset"
                $entry = $zip.GetEntry($path)
                if (!$entry) { $issues += "Missing $path"; continue }
                $stream = $entry.Open()
                $buffer = [IO.MemoryStream]::new()
                try {
                    $stream.CopyTo($buffer)
                    $data = [Text.Encoding]::ASCII.GetString($buffer.ToArray())
                    if ($data -match '(?i)[a-z]:[\\/](?:Users|Work)[\\/]|/home/[^/]+/' -or $data.Contains($root)) {
                        $issues += "Local build path in $path"
                    }
                } finally { $stream.Dispose(); $buffer.Dispose() }
            }
        }
    } finally { $zip.Dispose() }
}
foreach ($script in Get-ChildItem "$PSScriptRoot/wsl/auth-required-*.sh") {
    if ((Get-Content $script.FullName -Raw) -match '(?m)--pass\s|[>][A-Za-z0-9-]+-pw') {
        $issues += "Literal or command-line credential in $($script.Name)"
    }
}
foreach ($folder in @('tests/results','benchmarks/results','docs')) {
    $files = Get-ChildItem "$root/$folder" -Recurse -File
    foreach ($match in ($files | Select-String -List -Pattern '[a-z]:[\\/](?:Users|Work)[\\/]|/mnt/[a-z]/|/home/[^/]+/|\b172\.(?:1[6-9]|2\d|3[01])\.\d+\.\d+\b')) {
        $issues += "Local environment in $($match.Filename)"
    }
}
if ($issues.Count) { $issues | Sort-Object -Unique; throw "$($issues.Count) release checks failed." }
Write-Output 'Release checks passed.'
