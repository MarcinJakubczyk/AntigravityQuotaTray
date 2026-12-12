$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourcePath = Join-Path $repoRoot 'AntigravityQuotaTray/Assets/app.ico'
$outputDirectory = Join-Path $repoRoot 'assets'
$outputPath = Join-Path $outputDirectory 'project-icon.png'

$source = [System.IO.File]::OpenRead($sourcePath)
$output = [System.IO.MemoryStream]::new()
try {
    $decoder = [System.Windows.Media.Imaging.IconBitmapDecoder]::new(
        $source,
        [System.Windows.Media.Imaging.BitmapCreateOptions]::PreservePixelFormat,
        [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad)
    $frame = $decoder.Frames |
        Sort-Object -Property { $_.PixelWidth * $_.PixelHeight }, { $_.Format.BitsPerPixel } -Descending |
        Select-Object -First 1

    $encoder = [System.Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add($frame)
    $encoder.Save($output)

    [System.IO.Directory]::CreateDirectory($outputDirectory) | Out-Null
    [System.IO.File]::WriteAllBytes($outputPath, $output.ToArray())
}
finally {
    $source.Dispose()
    $output.Dispose()
}
