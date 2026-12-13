# 截取主屏一块区域到 PNG（只读屏幕，不注入输入）
param(
  [int]$X = 0, [int]$Y = 0, [int]$W = 1920, [int]$H = 1200,
  [string]$Out = "D:\Share\Scripts\Explore\fangcun\archive\shot.png"
)
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap $W, $H
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($X, $Y, 0, 0, (New-Object System.Drawing.Size $W, $H))
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
"saved: $Out ($W x $H from $X,$Y)"
