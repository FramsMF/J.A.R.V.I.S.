@echo off
setlocal EnableExtensions
pushd "%~dp0"
set "LOG=%~dp0build.log"
set "OUT=%~dp0JARVIS.exe"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"

>"%LOG%" echo JARVIS Desktop 0.5.2 - Glass Core, orbital glow, speech/listening pulse, Vosk voice input
>>"%LOG%" echo Date: %DATE% %TIME%
>>"%LOG%" echo Working directory: %CD%
>>"%LOG%" echo.

echo [1/4] Проверка компилятора...
if not exist "%CSC%" (
  echo ОШИБКА: не найден csc.exe .NET Framework 4.x.
  >>"%LOG%" echo ERROR: csc.exe not found at expected Framework paths.
  echo Полный журнал: "%LOG%"
  pause
  popd
  exit /b 1
)
echo Компилятор: %CSC%
>>"%LOG%" echo Compiler: %CSC%

set "SPEECH="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll" set "SPEECH=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll"
if not defined SPEECH if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\WPF\System.Speech.dll" set "SPEECH=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\WPF\System.Speech.dll"
if not defined SPEECH if exist "%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll" set "SPEECH=%WINDIR%\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll"
if not defined SPEECH if exist "%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\System.Speech.dll" set "SPEECH=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\System.Speech.dll"
if not defined SPEECH if exist "%ProgramFiles%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\System.Speech.dll" set "SPEECH=%ProgramFiles%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\System.Speech.dll"
if not defined SPEECH if exist "%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\Profile\Client\System.Speech.dll" set "SPEECH=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\Profile\Client\System.Speech.dll"
if not defined SPEECH if exist "%ProgramFiles%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\Profile\Client\System.Speech.dll" set "SPEECH=%ProgramFiles%\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.0\Profile\Client\System.Speech.dll"

if defined SPEECH (
  echo Найдена библиотека System.Speech.
  >>"%LOG%" echo System.Speech: %SPEECH%
  set "SPEECHREF=/reference:%SPEECH%"
) else (
  echo ВНИМАНИЕ: отдельный путь System.Speech.dll не найден. Пробуем ссылку по имени.
  >>"%LOG%" echo WARNING: System.Speech.dll not found in common locations; using assembly name.
  set "SPEECHREF=/reference:System.Speech.dll"
)

if not exist "%~dp0Program.cs" (
  echo ОШИБКА: не найден Program.cs рядом с build.bat.
  >>"%LOG%" echo ERROR: Program.cs missing.
  echo Полный журнал: "%LOG%"
  pause
  popd
  exit /b 1
)

if exist "%~dp0assets\jarvis_glass_core.png" (
  >>"%LOG%" echo Glass core asset: assets\jarvis_glass_core.png
) else (
  >>"%LOG%" echo WARNING: assets\jarvis_glass_core.png missing; vector fallback will be used.
)

echo [2/4] Компиляция JARVIS.exe...
>>"%LOG%" echo.
>>"%LOG%" echo Compiler output:
if not exist "%~dp0VoiceInput.cs" (
  echo ОШИБКА: не найден VoiceInput.cs.
  >>"%LOG%" echo ERROR: VoiceInput.cs missing.
  type "%LOG%"
  pause
  popd
  exit /b 1
)

"%CSC%" /nologo /target:winexe /platform:anycpu /out:"%OUT%" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll %SPEECHREF% "%~dp0Program.cs" "%~dp0VoiceInput.cs" "%~dp0DisciplineTracker.cs" "%~dp0SoundEventDetector.cs" >>"%LOG%" 2>&1
set "BUILD_RESULT=%ERRORLEVEL%"

if not "%BUILD_RESULT%"=="0" (
  echo.
  echo [3/4] СБОРКА НЕ УДАЛАСЬ. EXE не создан.
  echo Ниже вывод компилятора:
  echo --------------------------------------------------
  type "%LOG%"
  echo --------------------------------------------------
  echo Пришлите файл build.log для исправления.
  pause
  popd
  exit /b %BUILD_RESULT%
)

if not exist "%OUT%" (
  echo ОШИБКА: компилятор завершился без ошибки, но JARVIS.exe не найден.
  >>"%LOG%" echo ERROR: compiler returned success but output file is missing.
  type "%LOG%"
  pause
  popd
  exit /b 2
)

if not exist "%~dp0config.json" echo {}>"%~dp0config.json"

echo [4/4] ГОТОВО! Создан файл:
echo "%OUT%"
>>"%LOG%" echo SUCCESS: %OUT%
echo Журнал сборки сохранён в build.log.
echo Запустите JARVIS.exe двойным щелчком.
pause
popd
exit /b 0
