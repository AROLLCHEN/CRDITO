param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\Lcsc2Ad.App\Assets\Crdito.ico'),
    [string]$PreviewPath = (Join-Path $env:TEMP 'crdito-taskbar-icon-preview.png'),
    [string]$WizardDirectory
)

# The taskbar and Inno require raster containers. Render every size from the
# master geometry; never resize a smaller icon, and never rely on icon fonts.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework
[xml]$art = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\src\Lcsc2Ad.App\Assets\Crdito-dark.svg')
function Brush([string]$hex) { return [Windows.Media.SolidColorBrush]::new([Windows.Media.ColorConverter]::ConvertFromString($hex)) }
function Line([string]$data, [string]$color, [double]$weight) {
    $pen = [Windows.Media.Pen]::new((Brush $color),$weight)
    $pen.StartLineCap = 'Round'
    $pen.EndLineCap = 'Round'
    $pen.LineJoin = 'Round'
    $ctx.DrawGeometry($null,$pen,[Windows.Media.Geometry]::Parse($data))
}
function Draw-Mark([double]$x,[double]$y,[double]$scale) {
    $ctx.PushTransform([Windows.Media.TranslateTransform]::new($x,$y))
    $ctx.PushTransform([Windows.Media.ScaleTransform]::new($scale,$scale))
    foreach ($item in $art.svg.path) { Line $item.d $item.stroke ([double]$item.'stroke-width') }
    $node = $art.svg.circle
    $ctx.DrawEllipse((Brush $node.fill),$null,[Windows.Point]::new($node.cx,$node.cy),$node.r,$node.r)
    $ctx.Pop()
    $ctx.Pop()
}
function Render-Art([int]$width,[int]$height,[string]$kind) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $ctx = $visual.RenderOpen()
    $gradient = [Windows.Media.LinearGradientBrush]::new((Brush '#203B68').Color,(Brush '#061C33').Color,[double]62)
    if ($kind -eq 'Cover') {
        $ctx.PushTransform([Windows.Media.ScaleTransform]::new(($width/164),($height/314)))
        $ctx.DrawRectangle($gradient,$null,[Windows.Rect]::new(0,0,164,314))
        foreach ($offset in -2..2) {
            $ctx.PushTransform([Windows.Media.TranslateTransform]::new(($offset*13),0))
            Line 'M8 -8 V35 L78 105 V117 M155 324 V273 L85 203 V191' '#4352D6F4' 0.75
            $ctx.DrawEllipse((Brush '#9252D6F4'),$null,[Windows.Point]::new(78,117),1.7,1.7)
            $ctx.DrawEllipse((Brush '#9252D6F4'),$null,[Windows.Point]::new(85,191),1.7,1.7)
            $ctx.Pop()
        }
        Line 'M-5 99 H9 L35 125 V138 M170 210 H154 L128 184 V170 M-5 154 H35 M128 154 H175' '#6653D7F3' 1
        Draw-Mark 48 120 2.125
    } else {
        if ($kind -eq 'Small') {
            $ctx.DrawRectangle([Windows.Media.Brushes]::White,$null,[Windows.Rect]::new(0,0,$width,$height))
        }
        $side = if ($kind -eq 'Small') { $width * .67 } else { $width }
        $ctx.PushTransform([Windows.Media.TranslateTransform]::new((($width-$side)/2),(($height-$side)/2)))
        $ctx.PushTransform([Windows.Media.ScaleTransform]::new(($side/32),($side/32)))
        $ctx.DrawRoundedRectangle($gradient,[Windows.Media.Pen]::new((Brush '#698CAB'),0.45),[Windows.Rect]::new(0.5,0.5,31,31),7.25,7.25)
        Draw-Mark 3.2 3.2 0.8
        $ctx.Pop()
    }
    $ctx.Pop()
    $ctx.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($width,$height,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    if ($kind -eq 'Icon') {
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    } else {
        $bitmap = [Windows.Media.Imaging.FormatConvertedBitmap]::new($bitmap,[Windows.Media.PixelFormats]::Bgr24,$null,0)
        $encoder = [Windows.Media.Imaging.BmpBitmapEncoder]::new()
    }
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $buffer = [IO.MemoryStream]::new()
    try { $encoder.Save($buffer); return ,$buffer.ToArray() } finally { $buffer.Dispose() }
}

if ($WizardDirectory) {
    [IO.Directory]::CreateDirectory($WizardDirectory) | Out-Null
    [IO.File]::WriteAllBytes((Join-Path $WizardDirectory 'studio-cover.bmp'),(Render-Art 492 942 'Cover'))
    [IO.File]::WriteAllBytes((Join-Path $WizardDirectory 'studio-mark.bmp'),(Render-Art 165 174 'Small'))
}

$sizes = @(16,20,24,28,32,36,40,48,56,64,72,80,96,128,192,256)
$frames = foreach ($size in $sizes) { Render-Art $size $size 'Icon' }
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputPath))) | Out-Null
$writer = [IO.BinaryWriter]::new([IO.File]::Create($OutputPath))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $side = [byte]($sizes[$i] % 256)
        $writer.Write([byte[]]@($side,$side,0,0,1,0,32,0))
        $writer.Write([int]$frames[$i].Length)
        $writer.Write([int]$offset)
        $offset += $frames[$i].Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
} finally { $writer.Dispose() }
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($PreviewPath))) | Out-Null
[IO.File]::WriteAllBytes($PreviewPath,$frames[-1])
