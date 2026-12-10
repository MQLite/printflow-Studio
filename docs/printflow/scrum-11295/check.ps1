$ErrorActionPreference='Stop'
$r='D:\PrintFlowStudio\QA\SCRUM-11295'
$cases=@{row4=4;row5=5;abc=3;edges=2};$old='D:\PrintFlowStudio\QA\SCRUM-11286\marked-20261201';$maps=@{};Get-ChildItem "$r/samples/*-approved.json"|%{$m=Get-Content $_ -Raw|ConvertFrom-Json;$maps[$m.review.Id]=$m}
$rows=[Collections.Generic.List[object]]::new();$groups=[Collections.Generic.List[object]]::new();$all=$true
foreach($label in $cases.Keys){
 $start=Get-Content "$r/$label/started.json" -Raw|ConvertFrom-Json
 $out=if($label -eq 'row4'){Get-Content (Get-ChildItem "$r/$label/retry-*.json" | sort LastWriteTime | select -Last 1) -Raw|ConvertFrom-Json}else{Get-Content "$r/$label/outcome.json" -Raw|ConvertFrom-Json}
 $vm=$null -ne $out.Job; $job=if($vm){$out.Job}else{$start.job};$progress=if($vm){$out.Progress}else{$out.state}
 $attempt=@($progress.Attempts|? Outcome -eq 3);if($attempt.Count -ne 1){throw "publication count $label"}
 $ripath=Get-ChildItem $r -Recurse -File -Filter rip.json|? {$_.Directory.Name -eq ($attempt[0].AttemptId -replace '-','')};$rip=Get-Content $ripath.FullName -Raw|ConvertFrom-Json
 $prn="$r/published/$label.prn";$stream=[IO.File]::OpenRead($prn);$br=[IO.BinaryReader]::new($stream);$head=1..12|%{$br.ReadInt32()};$stride=$head[3];$cols=$head[5];$height=$head[4];
 if($rip.Layout.Objects.Count -ne $cases[$label] -or $head[7] -ne 5 -or $stream.Length -ne 48L+5L*$stride*$height){throw "raster $label"}
 $layout=@();foreach($o in $rip.Layout.Objects){
 $m=if($label -like 'row*'){Get-Content "$old/A-approved.json" -Raw|ConvertFrom-Json}else{$maps[$o.ReviewId.Value]};$k=$m.source;$w,$h=$m.pixels
 $pts=@();if($label -like 'row*'){$pts+=,@('ring',363,531,$true);$pts+=,@('hole',398,531,$false);$pts+=,@('border',4,4,$false)}else{
 $cx=[math]::Round($w/2,[MidpointRounding]::ToEven);$cy=[math]::Round($h/2,[MidpointRounding]::ToEven);$left=if($k -eq 'R'){236}else{0};$right=if($k -eq 'L'){$w-236}else{$w};
 $pts+=,@('cornerTL',($left+15),25,$true);$pts+=,@('cornerTR',($right-20),31,$true);$pts+=,@('cornerBL',($left+25),($h-25),$true);$pts+=,@('cornerBR',($right-30),($h-32),$true);$pts+=,@('ring',($cx-60),$cy,$true);$pts+=,@('hole',$cx,$cy,$false);$pts+=,@('arrowHead',($cx+120),($cy+130),$true);$pts+=,@('leftOfArrow',($cx-120),($cy+130),$false);$pts+=,@('clearUpper',$cx,6,$false);
 if($k -in @('L','R')){$ex=if($k -eq 'L'){$w-100}else{100};$pts+=,@('clearFacingEdge',$ex,31,$false)}
 }
 foreach($p in $pts){$name,$sx,$sy,$ink=$p;$xmm=$o.XMm;$ymm=$o.YMm;if($o.RotationDegrees -eq 90){$xmm+=($sy+0.5)*25.4/300;$ymm-=($sx+0.5)*25.4/300}else{$xmm+=($sx+0.5)*25.4/300;$ymm+=($sy+0.5)*25.4/300}
 $x=[int][math]::Floor(($rip.Layout.PageWidthMm-$xmm)*720/25.4);$y=[int][math]::Floor($ymm*2400/25.4);$startByte=[int][math]::Floor($x/4)-1
 if($startByte -lt 0 -or $startByte+3 -gt $stride -or $y-2 -lt 0 -or $y+2 -ge $height){throw "out of bounds $label"}
 $nonzero=@(0,0,0,0,0);for($j=0;$j -lt 5;$j++){for($dy=-2;$dy -le 2;$dy++){$stream.Position=48L+(5L*($y+$dy)+$j)*$stride+$startByte;$bytes=$br.ReadBytes(3);foreach($v in $bytes){if($v -ne 0){$nonzero[$j]++}}}}
 $expected=if($ink){$nonzero[4] -gt 0 -and ($nonzero[0]+$nonzero[1]+$nonzero[2]+$nonzero[3]) -gt 0}else{($nonzero|Measure-Object -Sum).Sum -eq 0};if(!$expected){$all=$false};
 $rows.Add([pscustomobject]@{case=$label;source=$k;copy=$o.CopyNumber;angle=$o.RotationDegrees;point=$name;sourceX=$sx;sourceY=$sy;rasterX=$x;rasterY=$y;expectedInk=$ink;nonzeroC=$nonzero[0];nonzeroM=$nonzero[1];nonzeroY=$nonzero[2];nonzeroK=$nonzero[3];nonzeroW=$nonzero[4];pass=$expected})
 }
 $pm=@($progress.Placements|? {$_.ReviewId.Value -eq $o.ReviewId.Value -and $_.CopyNumber -eq $o.CopyNumber})[0]
 $layout+=@([pscustomobject]@{source=$k;copy=$o.CopyNumber;plan=$pm;readback=$o})
 }
 $br.Dispose();$stream.Dispose()
 $groups.Add([pscustomobject]@{case=$label;entry=if($vm){'PrnLayoutViewModel.ConfirmCommand'}else{'PrnPublicationService.ExportAsync'};request=$job.RequestId;job=$job.JobId;attemptId=$attempt[0].AttemptId;allAttempts=$progress.Attempts;members=$job.Members;requestedPreset=$job.Preset;settings=$rip.Settings;route=$rip.OutputRoute;rip=$rip.CompletedRip;placements=$layout;page=@($rip.Layout.PageWidthMm,$rip.Layout.PageHeightMm);header=$head;document=$rip.Layout.DocumentPath;readbackJson=$ripath.FullName;target=$prn;bytes=(Get-Item $prn).Length;sha256=(Get-FileHash $prn).Hash})
}
$rows|Export-Csv "$r/probes.csv" -NoTypeInformation; $groups|ConvertTo-Json -Depth 13|Set-Content "$r/acceptance.json";$rows|group case,pass|select Count,Name; if(!$all){$rows|? {-not $_.pass}|format-table case,source,copy,angle,point,nonzeroW;throw 'One or more selected raster samples differ from expected source markers'}
