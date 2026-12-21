@echo off
rem Confronto dell'encoder fra la versione precedente (precedente\) e quella nuova (nuova\), sullo stesso PC.
rem Scrive tutto in risultato-NOMEPC.txt, accanto a questo file. Si puo' dare la durata di ogni giro in secondi (8).
setlocal
cd /d "%~dp0"
chcp 65001 >nul
set "SECS=%~1"
if "%SECS%"=="" set "SECS=8"
set "OUT=%~dp0risultato-%COMPUTERNAME%.txt"
echo Si apre un cronometro nel browser: portalo sullo schermo principale e premi F11.
echo Poi torna qui (Alt+Tab), premi un tasto e subito di nuovo Alt+Tab:
echo il cronometro deve restare in vista per tutta la prova, circa due minuti e mezzo.
start "" "%~dp0cronometro.html"
pause
timeout /t 5 /nobreak >nul
(
  echo === PC ===
  powershell -NoProfile -Command "(Get-CimInstance Win32_Processor).Name; Get-CimInstance Win32_VideoController | ForEach-Object { '{0} | driver {1} | {2} Hz' -f $_.Name, $_.DriverVersion, $_.CurrentRefreshRate }; [Environment]::OSVersion.VersionString"
  echo.
  echo === list ===
  "%~dp0nuova\altrove-cli.exe" list
) > "%OUT%" 2>&1

rem Precedente e nuova si alternano: se il PC si scalda o fa altro, tocca a tutte e due.
call :run precedente "H.264"
call :run nuova "H.264"
call :run precedente "H.264"
call :run nuova "H.264"
call :run precedente "HEVC" --hevc
call :run nuova "HEVC" --hevc
call :run precedente "HEVC" --hevc
call :run nuova "HEVC" --hevc
call :run precedente "latenza al minimo" --low-latency
call :run nuova "latenza al minimo" --low-latency
call :run nuova "guasto simulato" --simulate-failure 1

del "%~dp0prova.h264" "%~dp0prova.h265" >nul 2>&1
if exist "%~dp0prova.bmp" move /y "%~dp0prova.bmp" "%~dp0immagine-%COMPUTERNAME%.bmp" >nul
type "%OUT%"
echo.
findstr /c:"schermo era fermo" "%OUT%" >nul && echo ATTENZIONE: in qualche giro lo schermo era fermo. Rifai la prova con il cronometro in vista.
echo Fatto. Manda risultato-%COMPUTERNAME%.txt.
pause
exit /b 0

:run
echo %~1: %~2...
(
  echo.
  echo === %~1: %~2 ===
  "%~dp0%~1\altrove-cli.exe" record --seconds %SECS% --out "%~dp0prova.h264" %3 %4
) >> "%OUT%" 2>&1
exit /b 0
