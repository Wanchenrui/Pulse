# Single trace and sample dot from the HUD, centred in the square icon.
# The smallest tray sizes use narrower margins for the same legible trace.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$family=@(16,20,24,32,40,48,64,96,128,256)
$items=foreach($n in $family){
    $bitmap=[Drawing.Bitmap]::new($n,$n,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics=[Drawing.Graphics]::FromImage($bitmap)
    $base=[Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(19,39,49))
    $ink=[Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(255,147,169))
    $stroke=[Drawing.Pen]::new($ink,2.8)
    $path=[Drawing.Drawing2D.GraphicsPath]::new()
    $stream=[IO.MemoryStream]::new()
    try{
        $graphics.SmoothingMode=[Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.PixelOffsetMode=[Drawing.Drawing2D.PixelOffsetMode]::Half
        $graphics.ScaleTransform($n/32,$n/32)
        $path.AddArc(0,0,11,11,180,90)
        $path.AddArc(21,0,11,11,270,90)
        $path.AddArc(21,21,11,11,0,90)
        $path.AddArc(0,21,11,11,90,90)
        $path.CloseFigure()
        $graphics.FillPath($base,$path)
        $stroke.LineJoin=[Drawing.Drawing2D.LineJoin]::Round
        $stroke.StartCap=[Drawing.Drawing2D.LineCap]::Round
        $stroke.EndCap=[Drawing.Drawing2D.LineCap]::Round
        $graphics.TranslateTransform(16,16)
        $s=if($n -le 24){.92}else{.84}
        $graphics.ScaleTransform($s,$s)
        $graphics.TranslateTransform(-16,-12)
        $trace=[Drawing.PointF[]]@(
            [Drawing.PointF]::new(2,14),[Drawing.PointF]::new(7,14),
            [Drawing.PointF]::new(11,4),[Drawing.PointF]::new(15,4),
            [Drawing.PointF]::new(19,20),[Drawing.PointF]::new(23,12),
            [Drawing.PointF]::new(24,12))
        $graphics.DrawLines($stroke,$trace)
        $graphics.FillEllipse($ink,[single]26.55,[single]9.55,[single]4.9,[single]4.9)
        $bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png)
        [pscustomobject]@{Pixels=($n%256);Data=$stream.ToArray()}
    }finally{
        $graphics.Dispose();$bitmap.Dispose();$base.Dispose();$ink.Dispose();$stroke.Dispose();$path.Dispose();$stream.Dispose()
    }
}
$ico=[IO.MemoryStream]::new()
$writer=[IO.BinaryWriter]::new($ico)
try{
    $writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]$items.Count)
    $offset=6+16*$items.Count
    foreach($item in $items){
        $writer.Write([byte]$item.Pixels);$writer.Write([byte]$item.Pixels)
        $writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]32)
        $writer.Write([uint32]$item.Data.Length);$writer.Write([uint32]$offset)
        $offset+=$item.Data.Length
    }
    foreach($item in $items){$writer.Write([byte[]]$item.Data)}
    [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\Pulse.ico'),$ico.ToArray())
}finally{$writer.Dispose();$ico.Dispose()}
