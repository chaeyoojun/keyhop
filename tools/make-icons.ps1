# 캐릭터 원본(assets/if-robot.png)에서 아이콘 파일들을 만든다.
#   windows/keyhop.ico  실행 파일·설치 파일 아이콘
#   windows/head.png    트레이 아이콘에 쓰는 머리 그림 (실행 파일에 포함)
#   windows/head-blank.png, mac/head-blank.png  눈을 지운 머리 (화면 구석 캐릭터용)
#   mac/AppIcon.png     맥 앱 아이콘 (둘레 여백 포함)
#   docs/icon.png       README 용
# 원본의 주황 구슬 안테나는 빼고, 그 자리에 무선(와이파이) 표시를 그린다.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System; using System.Drawing; using System.Drawing.Imaging; using System.Runtime.InteropServices;
public static class IconTool {
  // fromY 아래쪽에서 불투명한 부분의 경계 (머리만 골라내기 위함)
  public static Rectangle Bounds(Bitmap b, int fromY) {
    BitmapData d = b.LockBits(new Rectangle(0,0,b.Width,b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    byte[] p = new byte[d.Stride*b.Height]; Marshal.Copy(d.Scan0, p, 0, p.Length); b.UnlockBits(d);
    int x0=b.Width,y0=b.Height,x1=-1,y1=-1;
    for (int y=fromY;y<b.Height;y++) for (int x=0;x<b.Width;x++) { if (p[y*d.Stride+x*4+3]<16) continue; if(x<x0)x0=x; if(x>x1)x1=x; if(y<y0)y0=y; if(y>y1)y1=y; }
    return Rectangle.FromLTRB(x0,y0,x1+1,y1+1);
  }
}
'@

$src = New-Object Drawing.Bitmap (Join-Path $root 'assets\if-robot.png')
$head = [IconTool]::Bounds($src, [int]($src.Height * 0.26))   # 위쪽의 구슬은 제외

function New-Graphics($bmp) {
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
  return $g
}

# inset: 바탕 둘레 여백 비율
function New-Icon([int]$size, [single]$inset) {
  $bmp = New-Object Drawing.Bitmap $size, $size
  $g = New-Graphics $bmp
  [single]$o = $size * $inset; [single]$w = $size - 2 * $o
  # 크림색 둥근 네모 바탕
  [single]$d = $w * 0.45
  $p = New-Object Drawing.Drawing2D.GraphicsPath
  $p.AddArc($o, $o, $d, $d, 180, 90); $p.AddArc($o + $w - $d, $o, $d, $d, 270, 90)
  $p.AddArc($o + $w - $d, $o + $w - $d, $d, $d, 0, 90); $p.AddArc($o, $o + $w - $d, $d, $d, 90, 90); $p.CloseFigure()
  $bg = New-Object Drawing.Drawing2D.LinearGradientBrush (New-Object Drawing.RectangleF $o, ($o - 1), $w, ($w + 2)), ([Drawing.Color]::FromArgb(255, 244, 224)), ([Drawing.Color]::FromArgb(255, 214, 160)), 90
  $g.FillPath($bg, $p)
  # 머리
  [single]$hw = $w * 0.74; [single]$hh = $hw * $head.Height / $head.Width
  $dst = New-Object Drawing.RectangleF ($o + ($w - $hw) / 2), ($o + $w * 0.93 - $hh), $hw, $hh
  $g.DrawImage($src, $dst, (New-Object Drawing.RectangleF $head.X, $head.Y, $head.Width, $head.Height), [Drawing.GraphicsUnit]::Pixel)
  # 무선 표시 (구슬 안테나 자리)
  [single]$cx = $o + $w * 0.685; [single]$cy = $o + $w * 0.305
  $orange = [Drawing.Color]::FromArgb(247, 140, 30)
  $pen = New-Object Drawing.Pen $orange, ($w * 0.038)
  $pen.StartCap = 'Round'; $pen.EndCap = 'Round'
  foreach ($r in 0.085, 0.155, 0.225) {
    [single]$rr = $w * $r
    $g.DrawArc($pen, $cx - $rr, $cy - $rr, $rr * 2, $rr * 2, 228, 84)
  }
  [single]$dot = $w * 0.03
  $g.FillEllipse((New-Object Drawing.SolidBrush $orange), $cx - $dot, $cy - $dot, $dot * 2, $dot * 2)
  $g.Dispose()
  return $bmp
}

function Get-Png($bmp) { $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); return , $ms.ToArray() }

(New-Icon 512 0).Save((Join-Path $root 'docs\icon.png'))
(New-Icon 1024 0.098).Save((Join-Path $root 'mac\AppIcon.png'))

# 트레이용 머리 그림
$hb = New-Object Drawing.Bitmap 256, ([int](256 * $head.Height / $head.Width))
$g = New-Graphics $hb
$g.DrawImage($src, (New-Object Drawing.Rectangle 0, 0, $hb.Width, $hb.Height), $head, [Drawing.GraphicsUnit]::Pixel)
$g.Dispose(); $hb.Save((Join-Path $root 'windows\head.png'))

# 눈을 지운 머리 그림 (화면 구석 캐릭터는 눈을 프로그램이 그려서 표정을 바꾼다)
# 눈 자리의 각 줄을 양옆 화면 색으로 이어 칠한다.
$blank = $src.Clone((New-Object Drawing.Rectangle 0, 0, $src.Width, $src.Height), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
$k = $src.Width / 1024.0
foreach ($eye in @(@(318, 456), @(551, 689))) {
  $x0 = [int]($eye[0] * $k); $x1 = [int]($eye[1] * $k)
  for ($y = [int](472 * $k); $y -le [int](648 * $k); $y++) {
    $ca = $blank.GetPixel($x0 - 1, $y); $cb = $blank.GetPixel($x1 + 1, $y)
    for ($x = $x0; $x -le $x1; $x++) {
      $f = ($x - $x0 + 1) / ($x1 - $x0 + 2)
      $blank.SetPixel($x, $y, [Drawing.Color]::FromArgb(255, [int]($ca.R + ($cb.R - $ca.R) * $f), [int]($ca.G + ($cb.G - $ca.G) * $f), [int]($ca.B + ($cb.B - $ca.B) * $f)))
    }
  }
}
$hb2 = New-Object Drawing.Bitmap 256, ([int](256 * $head.Height / $head.Width))
$g = New-Graphics $hb2
$g.DrawImage($blank, (New-Object Drawing.Rectangle 0, 0, $hb2.Width, $hb2.Height), $head, [Drawing.GraphicsUnit]::Pixel)
$g.Dispose(); $hb2.Save((Join-Path $root 'windows\head-blank.png')); $hb2.Save((Join-Path $root 'mac\head-blank.png'))
"head bounds: $head"

# .ico (PNG 를 담은 여러 크기)
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($s in $sizes) { , (Get-Png (New-Icon $s 0)) }
$fs = [IO.File]::Create((Join-Path $root 'windows\keyhop.ico')); $bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  [byte]$b = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
  $bw.Write($b); $bw.Write($b); $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([int]$images[$i].Length); $bw.Write([int]$offset)
  $offset += $images[$i].Length
}
foreach ($img in $images) { $bw.Write([byte[]]$img) }
$bw.Close(); $src.Dispose()
'icons written'
