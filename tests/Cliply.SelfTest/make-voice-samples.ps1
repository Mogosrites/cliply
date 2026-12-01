# Generates synthetic speech samples (16 kHz mono PCM) with the installed Windows voices for the
# voice-command self-test. Usage: powershell -ExecutionPolicy Bypass -File make-voice-samples.ps1 <outDir>
param([Parameter(Mandatory)] [string]$OutDir)
Add-Type -AssemblyName System.Speech
New-Item -ItemType Directory -Force $OutDir | Out-Null
$synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
$voices = $synth.GetInstalledVoices() | ForEach-Object { $_.VoiceInfo }
$en = ($voices | Where-Object { $_.Culture.Name -like 'en-*' } | Select-Object -First 1).Name
$de = ($voices | Where-Object { $_.Culture.Name -like 'de-*' } | Select-Object -First 1).Name
$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 16000, ([System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen), ([System.Speech.AudioFormat.AudioChannel]::Mono)

# name = expected match ("" = must NOT trigger), voice, text
$samples = @(
    @('pos_en_clip_that', 'clip that', $en, 'Clip that.'),
    @('pos_en_sentence', 'clip that', $en, 'Oh my god, what a shot. Clip that!'),
    @('pos_de_fussball', 'fußball', $de, 'Fußball.'),
    @('pos_de_sentence', 'fußball', $de, 'Heute Abend schauen wir Fußball.'),
    @('neg_en_callouts', '', $en, 'Push B site, he is low. I need a heal, rotate to A now.'),
    @('neg_en_chat', '', $en, 'That was a close round. Let us buy rifles this time.'),
    @('neg_de_chat', '', $de, 'Ich gehe heute Abend mit meinen Freunden essen und danach spielen wir noch eine Runde.'),
    @('neg_de_game', '', $de, 'Achtung, links kommen zwei Gegner. Ich habe keine Munition mehr.'),
    # continuous talking without a pause after the command (typical in-game chatter, no commas = no pauses)
    @('cont_en_start', 'clip that', $en, 'Clip that oh my god did you see that he was one shot and I still hit him that was insane let us go next round we push B again together'),
    @('cont_en_middle', 'clip that', $en, 'He was one shot and I flicked him clip that bro that was so clean I can not believe it let us go we win this round for sure'),
    @('cont_de_start', 'fußball', $de, 'Fußball und dann hat er einfach abgezogen unglaublich was für ein Tor das muss ich unbedingt meinen Freunden zeigen komm wir spielen noch eine Runde'),
    # similar sounding words that must not trigger
    @('neg_en_similar', '', $en, 'Click that button and flick that guy then kill that one I clipped the wall and that clip was old so clean that up'),
    @('neg_de_similar', '', $de, 'Mein Fuß tut weh und der Ball ist weg wir spielen lieber Handball oder Basketball')
)
Remove-Item (Join-Path $OutDir 'expected.txt') -ErrorAction SilentlyContinue
foreach ($s in $samples) {
    $synth.SelectVoice($s[2])
    $synth.Rate = 0
    $file = Join-Path $OutDir ($s[0] + '.wav')
    $synth.SetOutputToWaveFile($file, $fmt)
    $synth.Speak($s[3])
    $synth.SetOutputToNull()
    Add-Content (Join-Path $OutDir 'expected.txt') "$($s[0])|$($s[1])"
}
Write-Host "voices: en=$en de=$de"
Get-ChildItem $OutDir -Filter *.wav | ForEach-Object { '{0}  {1:N1} s' -f $_.Name, (($_.Length - 44) / 32000) }
