СБОРКА JARVIS DESKTOP 0.5.0 — VOICE INPUT

1. Запустите build.bat.
2. При успешной сборке рядом появится JARVIS.exe.
3. При ошибке приложите build.log.

Компиляция использует .NET Framework 4.x, System.Windows.Forms, System.Drawing, System.Web.Extensions и System.Speech.
Для Windows 7 x64 собирайте непосредственно на целевом ноутбуке.

Голосовой ввод требует отдельно добавить нативные DLL Vosk и русскую модель в папку voice согласно VOICE_INPUT_SETUP_RU.md. Без этих компонентов приложение и текстовый чат работают, но кнопка голосового ввода покажет подсказку.
