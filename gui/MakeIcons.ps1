# Original black-and-tan village dog. Run with Windows PowerShell -STA to
# regenerate the checked-in icons; the normal build needs no artwork tools.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore,WindowsBase
function brush([string]$c) {
  $tones=$c.Split('/')
  $a=[Windows.Media.ColorConverter]::ConvertFromString('#'+$tones[0]);
  if($tones.Length -eq 1){return [Windows.Media.SolidColorBrush]::new($a)}
  $b=[Windows.Media.ColorConverter]::ConvertFromString('#'+$tones[1]);
  return [Windows.Media.LinearGradientBrush]::new($a,$b,72)
}
function ink($c,$w) {
  if(!$w){return $null}
  $v=[Windows.Media.Pen]::new((brush $c),$w)
  $v.LineJoin='Round'; $v.StartLineCap='Round';$v.EndLineCap='Round';return $v
}
function p($color,$path,$stroke=0,$edge='131D2E') {
  $dc.DrawGeometry((brush $color),(ink $edge $stroke),[Windows.Media.Geometry]::Parse($path))
}
function l($color,$w,$path) {
  $dc.DrawGeometry($null,(ink $color $w),[Windows.Media.Geometry]::Parse($path))
}
function o($color,$x,$y,$rx,$ry) { $dc.DrawEllipse((brush $color),$null,[Windows.Point]::new($x,$y),$rx,$ry) }
function spark($x,$y,$r,$c) {
  $dc.PushTransform([Windows.Media.TranslateTransform]::new($x,$y));$dc.PushTransform([Windows.Media.ScaleTransform]::new($r/20,$r/20))
  p $c 'M0 -22 C3 -8 6 -4 19 0 C6 3 3 8 0 22 C-3 8 -6 3 -19 0 C-6 -4 -3 -8 0 -22Z'
  $dc.Pop();$dc.Pop()
}
function pupil($x,$y,$sx,$sy,$tilt){
  $dc.PushTransform([Windows.Media.TranslateTransform]::new($x,$y));$dc.PushTransform([Windows.Media.RotateTransform]::new($tilt));$dc.PushTransform([Windows.Media.ScaleTransform]::new($sx,$sy))
  p '131B29' 'M-45 -9 Q-37 -8 -31 -15 C-14 -36 18 -32 29 -12 C38 6 28 28 4 31 C-15 33 -31 22 -34 6 Q-35 -2 -45 -9Z'
  p 'FFE8C6' 'M-30 -2 Q-25 -13 -15 -16 L-8 23 Q-26 19 -30 -2Z'
  o '70432B/FCC15C' 1 1 24 26
  p 'FFCF72' 'M-20 11 Q1 24 23 7 Q18 27 0 26 Q-14 25 -20 11Z'
  o '131928' 3 -3 17 20
  o 'FFFFFF' -7 -11 8.2 8.2
  o 'FFEDC5' 14 10 3.6 3.6
  l 'FFE892' 2.8 'M-10 19 Q-5 22 0 22'
  $dc.Pop();$dc.Pop();$dc.Pop()
}
function tag($x,$y,$r){
  o '132039' $x $y ($r+4) ($r+4);o 'FFE39A/E39A40' $x $y $r $r;o '2866BF/244094' $x $y ($r-5) ($r-5); spark $x $y ($r-9) 'FFF1B8'
}
function Portrait([bool]$cli) {
  # Blue collar with brass star tag
  p '274D9D/1D3268' 'M136 375 Q192 353 354 375 L352 430 Q348 456 305 468 Q191 475 126 425 Q121 417 136 375Z' 9
  p '5FA8FF/3774DD' 'M133 397 C173 428 261 449 343 427 L341 440 Q250 487 132 421Z'
  l 'A5DCFF' 3 'M144 414 Q180 437 221 441'
  # Far ear
  p '354258/192134' 'M292 117 Q323 69 382 28 Q400 16 406 35 Q428 108 397 197 L323 182Z' 10
  p 'CB693A/F9AE51' 'M328 115 Q353 78 389 54 Q403 116 379 167Z'
  p '73403B' 'M353 120 Q368 88 384 80 L382 111 L374 102 L370 133Z'
  p 'FFCD78' 'M364 143 L379 116 L378 132 L395 121 L388 150Z'
  # Neck and rounded head
  p '313E53/151D2C' 'M87 215 C111 120 191 86 270 93 Q260 83 242 81 Q270 73 298 96 Q291 85 288 84 C361 94 400 151 414 205 Q424 245 416 270 Q432 291 430 314 Q424 349 402 366 Q392 397 355 415 C288 454 184 432 116 400 Q93 389 66 384 L82 374 Q56 365 39 339 Q53 341 64 330 Q42 321 36 309 Q58 310 68 287 Q62 291 48 288 C72 269 64 252 87 215Z' 10
  # Near ear and ear lining
  p '35465F/192233' 'M84 249 Q48 185 56 73 Q58 26 79 34 Q149 57 210 145 L157 231Z'
  l '131D2E' 10 'M81 233 Q49 169 56 73 Q58 26 79 34 Q144 54 199 127'
  p '52667E' 'M63 79 Q64 43 78 42 Q137 65 183 123 Q125 80 95 70 L83 68 L75 83 L71 117Z'
  p 'E58341/FFBB5D' 'M94 206 Q68 156 78 70 Q134 94 169 157 Q142 158 131 180Z'
  p '683A37/9E4E39' 'M100 184 Q82 136 88 93 Q123 115 146 160 L117 186Z'
  p 'FFD58A' 'M99 206 Q85 180 92 147 L106 164 L112 137 L126 164 L146 150 L141 175 L157 172 L113 211Z'
  p '28374E/1D283B' 'M77 243 Q108 184 170 167 L157 182 Q203 156 229 168 Q183 188 173 230 L123 287 L79 273Z'
  p '54677D' 'M111 217 Q120 200 149 189 L133 203 L154 198 L124 220Z'
  # Forest-blue rim and soft cheek tufts
  p '42546B' 'M189 130 Q225 94 282 101 L274 91 Q318 101 343 122 L309 114 L321 127 Q252 107 189 130Z'
  p '35465D' 'M77 250 Q95 224 116 222 Q90 244 87 268 L99 261 Q86 279 74 277Z'
  p '233047' 'M93 293 Q54 326 87 343 L64 346 Q73 365 133 370 L140 330Z'
  p 'DB7433/FFB34E' 'M96 292 Q150 250 207 285 Q214 289 218 296 L219 278 Q247 296 255 315 Q267 294 292 296 Q311 297 326 296 Q359 250 403 267 L400 253 Q421 265 423 298 Q425 341 394 364 Q378 395 351 411 Q220 457 118 370 L136 373 Q94 351 83 318 L103 328Z'
  p 'FFB855/FFE6A4' 'M100 303 Q153 275 198 307 L197 295 Q232 305 250 336 Q266 312 308 322 L348 318 Q381 282 417 293 Q419 344 387 366 Q380 395 346 411 Q238 450 133 374 L158 378 Q108 350 104 329 L120 334Z'
  p 'FFE8AD/FFF0C8' 'M193 368 Q231 391 259 386 Q289 364 324 367 L399 345 Q375 419 315 421 C244 423 218 395 193 368Z'
  # Two unmistakable tan 'extra eyes'
  p 'FFCB66/EB8838' 'M184 201 C180 174 231 158 253 187 C274 216 234 197 210 204 Q185 212 184 201Z'
  p 'FFE29C' 'M187 194 Q193 173 224 177 Q201 180 195 194Z'
  p 'FFCD68/EE903C' 'M340 192 C349 168 379 162 390 184 Q398 201 376 197 Q363 193 348 199 Q337 202 340 192Z'
  p 'FFE09C' 'M346 188 Q358 169 375 176 Q359 177 346 188Z'
  p '182130' 'M168 244 Q211 200 254 222 Q277 234 279 264 Q264 260 245 278 Q212 294 188 266Z'
  p '182130' 'M340 242 Q348 208 380 208 Q405 213 405 249 L369 269Z'
  pupil 228 248 1.05 1.06 -3
  pupil 375 237 0.79 0.94 -5
  # Nose bridge and cream muzzle
  p '35445A/243045' 'M291 219 Q307 236 318 231 Q337 251 350 279 L351 299 L297 313 Q310 278 291 219Z'
  p 'F19B48/FFE4A0' 'M243 344 Q254 304 290 303 L288 289 Q313 303 337 294 L361 280 L359 293 Q393 278 415 293 Q442 311 425 343 Q414 373 378 374 L334 372 Q265 401 243 344Z'
  p 'FFF1C9/FFDEA0' 'M242 345 C262 316 285 308 333 326 Q367 312 401 293 Q439 300 425 337 Q413 361 383 365 L350 359 Q289 390 242 345Z'
  p '171C29/0F1625' 'M301 313 C299 286 383 273 394 298 C405 318 371 346 354 347 C335 349 305 331 301 313Z'
  p '64768A/354559' 'M310 307 C316 290 372 286 384 297 Q366 301 353 312 Q336 305 310 307Z'
  l 'AFBECA' 4.5 'M325 298 Q337 293 353 294'
  p '080F1C' 'M312 321 Q310 311 323 316 L334 328Z M386 311 Q383 302 376 313 L371 324Z'
  l '442B29' 6.7 'M354 344 L355 358 Q314 390 262 349 M355 358 Q389 375 410 344'
  l 'D09554' 3.5 'M324 390 Q340 395 353 387'
  o 'C18447' 276 330 3.6 3.3; o 'C18447' 290 341 3.1 3.1; o 'C18447' 274 343 2.2 2.2
  l 'F29955' 4.8 'M154 316 l-4 8 M169 314 l-4 9 M183 315 l-4 8'
  tag 260 451 30
  if ($cli) {
    # Keep the two tan brows and both eyes visible on the command-line icon.
    $badge = [Windows.Rect]::new(301, 337, 204, 164)
    $dc.DrawRoundedRectangle((brush '20366C/14254D'), (ink 'FFFFFF' 10), $badge, 31, 31)
    p 'FFFFFF' 'M328 382 L347 363 L405 418 L347 474 L328 455 L365 418 Z M403 445 H475 V471 H403 Z'
  }
}

function RenderPortrait([bool]$cli) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    Portrait $cli
    $dc.Close()
    $image = [Windows.Media.Imaging.RenderTargetBitmap]::new(2048, 2048, 384, 384, 'Pbgra32')
    $image.Render($visual)
    return $image
}

function Frame([int]$size, $image) {
    $scaled = [Windows.Media.Imaging.TransformedBitmap]::new($image, [Windows.Media.ScaleTransform]::new($size/2048, $size/2048))
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($scaled))
    $stream = [IO.MemoryStream]::new()
    $encoder.Save($stream)
    return ,$stream.ToArray()
}

foreach ($name in 'AstraProbe', 'AstraProbe.Cli') {
    $sizes = 16,20,24,32,40,48,64,96,128,256
    $image = RenderPortrait ($name -eq 'AstraProbe.Cli')
    $frames = foreach ($size in $sizes) { Frame $size $image }
    $writer = [IO.BinaryWriter]::new([IO.File]::Create("$PSScriptRoot\$name.ico"))
    try {
        $writer.Write([int16]0); $writer.Write([int16]1); $writer.Write([int16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($i=0; $i -lt $sizes.Count; $i++) {
            $side = [byte]($sizes[$i] % 256)
            $writer.Write($side); $writer.Write($side); $writer.Write([int16]0)
            $writer.Write([int16]1); $writer.Write([int16]32)
            $writer.Write([int]$frames[$i].Length); $writer.Write([int]$offset)
            $offset += $frames[$i].Length
        }
        foreach ($frame in $frames) { $writer.Write([byte[]]$frame) }
    } finally { $writer.Dispose() }
}
