# Package the generated master as a multi-resolution Windows icon.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$taskRoot = if ($PSScriptRoot) { Split-Path -Parent $PSScriptRoot } else { (Get-Location).Path }
$taskMaster = Join-Path $taskRoot 'src/BarracudaX/Assets/headphones-master.png'
$taskTarget = Join-Path $taskRoot 'src/BarracudaX/Assets/BarracudaX.ico'
$taskSource = [Drawing.Image]::FromFile($taskMaster)
$taskFrames = [Collections.Generic.List[object]]::new()
try {
    foreach ($taskSize in @(16, 20, 24, 32, 40, 48, 64, 128, 256)) {
        $taskBitmap = [Drawing.Bitmap]::new($taskSize, $taskSize, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $taskGraphics = [Drawing.Graphics]::FromImage($taskBitmap)
        $taskGraphics.Clear([Drawing.Color]::Transparent)
        $taskGraphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $taskGraphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
        $taskGraphics.DrawImage($taskSource, 0, 0, $taskSize, $taskSize)
        $taskMemory = [IO.MemoryStream]::new()
        $taskBitmap.Save($taskMemory, [Drawing.Imaging.ImageFormat]::Png)
        $taskFrames.Add(@{ Size = $taskSize; Data = $taskMemory.ToArray() })
        $taskMemory.Dispose(); $taskGraphics.Dispose(); $taskBitmap.Dispose()
    }
    $taskWriter = [IO.BinaryWriter]::new([IO.File]::Create($taskTarget))
    try {
        $taskWriter.Write([uint16]0); $taskWriter.Write([uint16]1); $taskWriter.Write([uint16]$taskFrames.Count)
        $taskOffset = 6 + 16 * $taskFrames.Count
        foreach ($taskFrame in $taskFrames) {
            $taskDimension = if ($taskFrame.Size -eq 256) { 0 } else { $taskFrame.Size }
            $taskWriter.Write([byte]$taskDimension); $taskWriter.Write([byte]$taskDimension)
            $taskWriter.Write([uint16]0); $taskWriter.Write([uint16]1); $taskWriter.Write([uint16]32)
            $taskWriter.Write([uint32]$taskFrame.Data.Length); $taskWriter.Write([uint32]$taskOffset)
            $taskOffset += $taskFrame.Data.Length
        }
        foreach ($taskFrame in $taskFrames) { $taskWriter.Write([byte[]]$taskFrame.Data) }
    } finally { $taskWriter.Dispose() }
} finally { $taskSource.Dispose() }
