using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace JarvisDesktop
{
    // Тонкая обёртка над официальным C API Vosk. Нативные DLL располагаются
    // отдельно в voice\runtime; русская модель — в voice\models.
    internal static class VoskOffline
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_set_log_level")]
        private static extern void NativeSetLogLevel(int level);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_new")]
        private static extern IntPtr NativeModelNew(IntPtr pathUtf8);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_model_free")]
        private static extern void NativeModelFree(IntPtr model);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_new")]
        private static extern IntPtr NativeRecognizerNew(IntPtr model, float sampleRate);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_accept_waveform")]
        private static extern int NativeAcceptWaveform(IntPtr recognizer, byte[] data, int length);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_final_result")]
        private static extern IntPtr NativeFinalResult(IntPtr recognizer);

        [DllImport("libvosk.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "vosk_recognizer_free")]
        private static extern void NativeRecognizerFree(IntPtr recognizer);

        public static IntPtr LoadModel(string runtimePath, string modelPath)
        {
            string library = Path.Combine(runtimePath, "libvosk.dll");
            if (!File.Exists(library))
                throw new FileNotFoundException("Не найден libvosk.dll в " + runtimePath);
            if (!Directory.Exists(modelPath))
                throw new DirectoryNotFoundException("Не найдена русская модель Vosk: " + modelPath);

            // Упрощаем поиск зависимостей MinGW, лежащих рядом с libvosk.dll.
            if (!SetDllDirectory(runtimePath))
                throw new InvalidOperationException("Windows не смогла добавить каталог Vosk в путь поиска DLL. Код: " + Marshal.GetLastWin32Error());

            NativeSetLogLevel(-1);
            // Vosk C API принимает путь как UTF-8 char*. Это также поддерживает
            // каталоги Windows с русскими буквами в имени.
            byte[] pathBytes = Encoding.UTF8.GetBytes(modelPath + "\0");
            IntPtr pathPointer = Marshal.AllocHGlobal(pathBytes.Length);
            IntPtr model = IntPtr.Zero;
            try
            {
                Marshal.Copy(pathBytes, 0, pathPointer, pathBytes.Length);
                model = NativeModelNew(pathPointer);
            }
            finally
            {
                Marshal.FreeHGlobal(pathPointer);
            }
            if (model == IntPtr.Zero)
                throw new InvalidOperationException("Vosk не смог загрузить русскую модель. Проверьте структуру каталога модели.");
            return model;
        }

        public static string Recognize(IntPtr model, byte[] pcm16k, int sampleRate)
        {
            if (model == IntPtr.Zero) throw new InvalidOperationException("Модель Vosk не загружена.");
            if (pcm16k == null || pcm16k.Length == 0) throw new InvalidOperationException("Аудиозапись пуста.");

            IntPtr recognizer = NativeRecognizerNew(model, (float)sampleRate);
            if (recognizer == IntPtr.Zero) throw new InvalidOperationException("Не удалось создать распознаватель Vosk.");
            try
            {
                int resultCode = NativeAcceptWaveform(recognizer, pcm16k, pcm16k.Length);
                if (resultCode < 0) throw new InvalidOperationException("Vosk не смог обработать аудиозапись.");
                IntPtr resultPointer = NativeFinalResult(recognizer);
                string json = ReadUtf8NullTerminated(resultPointer);
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 1024 * 1024;
                Dictionary<string, object> result = serializer.Deserialize<Dictionary<string, object>>(json);
                object text;
                if (result != null && result.TryGetValue("text", out text)) return Convert.ToString(text).Trim();
                return "";
            }
            finally
            {
                NativeRecognizerFree(recognizer);
            }
        }

        public static void FreeModel(IntPtr model)
        {
            if (model != IntPtr.Zero) NativeModelFree(model);
        }

        private static string ReadUtf8NullTerminated(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return "";
            List<byte> bytes = new List<byte>();
            for (int i = 0; i < 1024 * 1024; i++)
            {
                byte value = Marshal.ReadByte(pointer, i);
                if (value == 0) break;
                bytes.Add(value);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }
    }

    // Захват PCM с устройства записи через штатный WinMM API Windows 7.
    // Устройство SHUNCCM ищется по имени, указанному в настройках JARVIS.
    internal static class WaveInCapture
    {
        private const uint CallbackEvent = 0x00050000;
        private const uint WaveFormatPcm = 1;
        private const uint HeaderDone = 1;
        private const uint WaitObject0 = 0;
        private const uint WaitTimeout = 258;
        private const int BufferBytes = 8192;
        private const int BufferCount = 4;
        // Порог остаётся низким для тихих USB-микрофонов SHUNCCM.
        private const double SpeechPresenceRms = 22.0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WaveInCaps
        {
            public ushort wMid;
            public ushort wPid;
            public uint vDriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szPname;
            public uint dwFormats;
            public ushort wChannels;
            public ushort wReserved1;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public UIntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public UIntPtr reserved;
        }

        [DllImport("winmm.dll", EntryPoint = "waveInGetNumDevs")]
        private static extern uint WaveInGetNumDevs();

        [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", CharSet = CharSet.Unicode)]
        private static extern uint WaveInGetDevCaps(IntPtr deviceId, ref WaveInCaps caps, uint size);

        [DllImport("winmm.dll", EntryPoint = "waveInOpen")]
        private static extern uint WaveInOpen(out IntPtr handle, uint deviceId, ref WaveFormatEx format,
            IntPtr callback, IntPtr instance, uint flags);

        [DllImport("winmm.dll", EntryPoint = "waveInPrepareHeader")]
        private static extern uint WaveInPrepareHeader(IntPtr handle, IntPtr header, uint size);

        [DllImport("winmm.dll", EntryPoint = "waveInAddBuffer")]
        private static extern uint WaveInAddBuffer(IntPtr handle, IntPtr header, uint size);

        [DllImport("winmm.dll", EntryPoint = "waveInStart")]
        private static extern uint WaveInStart(IntPtr handle);

        [DllImport("winmm.dll", EntryPoint = "waveInStop")]
        private static extern uint WaveInStop(IntPtr handle);

        [DllImport("winmm.dll", EntryPoint = "waveInReset")]
        private static extern uint WaveInReset(IntPtr handle);

        [DllImport("winmm.dll", EntryPoint = "waveInUnprepareHeader")]
        private static extern uint WaveInUnprepareHeader(IntPtr handle, IntPtr header, uint size);

        [DllImport("winmm.dll", EntryPoint = "waveInClose")]
        private static extern uint WaveInClose(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        public static List<string> GetDeviceNames()
        {
            List<string> names = new List<string>();
            uint count = WaveInGetNumDevs();
            for (int i = 0; i < count; i++)
            {
                WaveInCaps caps = new WaveInCaps();
                uint result = WaveInGetDevCaps(new IntPtr(i), ref caps, (uint)Marshal.SizeOf(typeof(WaveInCaps)));
                if (result == 0 && !String.IsNullOrWhiteSpace(caps.szPname)) names.Add(caps.szPname.Trim());
            }
            return names;
        }

        // Подписи содержат индекс устройства, потому что две USB-камеры
        // могут публиковать микрофоны с одинаковым именем SHUNCCM.
        public static List<string> GetDeviceLabels()
        {
            List<string> labels = new List<string>();
            uint count = WaveInGetNumDevs();
            for (int i = 0; i < count; i++)
            {
                WaveInCaps caps = new WaveInCaps();
                uint result = WaveInGetDevCaps(new IntPtr(i), ref caps, (uint)Marshal.SizeOf(typeof(WaveInCaps)));
                if (result == 0 && !String.IsNullOrWhiteSpace(caps.szPname))
                    labels.Add(i.ToString() + " | " + caps.szPname.Trim());
            }
            return labels;
        }

        public static string GetDeviceName(int deviceId)
        {
            if (deviceId < 0 || deviceId >= WaveInGetNumDevs()) return "";
            WaveInCaps caps = new WaveInCaps();
            if (WaveInGetDevCaps(new IntPtr(deviceId), ref caps, (uint)Marshal.SizeOf(typeof(WaveInCaps))) != 0) return "";
            return (caps.szPname ?? "").Trim();
        }

        public static int FindDevice(string preferredName, int preferredIndex)
        {
            if (preferredIndex >= 0 && preferredIndex < WaveInGetNumDevs())
            {
                string indexedName = GetDeviceName(preferredIndex);
                if (String.IsNullOrWhiteSpace(preferredName) ||
                    indexedName.IndexOf(preferredName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    preferredName.IndexOf(indexedName, StringComparison.OrdinalIgnoreCase) >= 0)
                    return preferredIndex;
            }
            return FindDevice(preferredName);
        }

        public static int FindDevice(string preferredName)
        {
            uint count = WaveInGetNumDevs();
            int partialMatch = -1;
            for (int i = 0; i < count; i++)
            {
                WaveInCaps caps = new WaveInCaps();
                if (WaveInGetDevCaps(new IntPtr(i), ref caps, (uint)Marshal.SizeOf(typeof(WaveInCaps))) != 0) continue;
                string name = (caps.szPname ?? "").Trim();
                if (String.Equals(name, preferredName, StringComparison.OrdinalIgnoreCase)) return i;
                if (!String.IsNullOrWhiteSpace(preferredName) && name.IndexOf(preferredName, StringComparison.OrdinalIgnoreCase) >= 0) partialMatch = i;
            }
            return partialMatch;
        }

        public static byte[] Record(int deviceId, Func<bool> stopRequested, int maximumSeconds, out int sampleRate)
        {
            return Record(deviceId, stopRequested, maximumSeconds, out sampleRate, null);
        }

        public static byte[] Record(int deviceId, Func<bool> stopRequested, int maximumSeconds,
            out int sampleRate, Action<double> levelCallback)
        {
            // Большинство USB-камер поддерживает 48 кГц; при отказе драйвера пробуем 44,1 кГц.
            int[] rates = new int[] { 48000, 44100, 16000 };
            IntPtr input = IntPtr.Zero;
            IntPtr eventHandle = IntPtr.Zero;
            List<IntPtr> headers = new List<IntPtr>();
            List<IntPtr> buffers = new List<IntPtr>();
            List<IntPtr> preparedHeaders = new List<IntPtr>();
            MemoryStream audio = new MemoryStream();
            int selectedRate = 0;
            uint openResult = 0;

            try
            {
                eventHandle = CreateEvent(IntPtr.Zero, false, false, null);
                if (eventHandle == IntPtr.Zero) throw new InvalidOperationException("Не удалось создать событие аудиозахвата Windows.");

                for (int r = 0; r < rates.Length; r++)
                {
                    WaveFormatEx format = new WaveFormatEx();
                    format.wFormatTag = (ushort)WaveFormatPcm;
                    format.nChannels = 1;
                    format.nSamplesPerSec = (uint)rates[r];
                    format.wBitsPerSample = 16;
                    format.nBlockAlign = 2;
                    format.nAvgBytesPerSec = (uint)(rates[r] * 2);
                    format.cbSize = 0;
                    openResult = WaveInOpen(out input, (uint)deviceId, ref format, eventHandle, IntPtr.Zero, CallbackEvent);
                    if (openResult == 0) { selectedRate = rates[r]; break; }
                    input = IntPtr.Zero;
                }
                if (input == IntPtr.Zero)
                    throw new InvalidOperationException("Драйвер SHUNCCM не поддержал форматы PCM 48/44,1/16 кГц. Код WinMM: " + openResult);

                uint headerSize = (uint)Marshal.SizeOf(typeof(WaveHeader));
                for (int i = 0; i < BufferCount; i++)
                {
                    IntPtr buffer = Marshal.AllocHGlobal(BufferBytes);
                    IntPtr header = Marshal.AllocHGlobal((int)headerSize);
                    WaveHeader h = new WaveHeader();
                    h.lpData = buffer;
                    h.dwBufferLength = BufferBytes;
                    h.dwBytesRecorded = 0;
                    h.dwFlags = 0;
                    h.dwLoops = 0;
                    Marshal.StructureToPtr(h, header, false);
                    buffers.Add(buffer);
                    headers.Add(header);
                    uint prep = WaveInPrepareHeader(input, header, headerSize);
                    if (prep != 0) throw new InvalidOperationException("Не удалось подготовить аудиобуфер. Код WinMM: " + prep);
                    preparedHeaders.Add(header);
                    uint add = WaveInAddBuffer(input, header, headerSize);
                    if (add != 0) throw new InvalidOperationException("Не удалось добавить аудиобуфер. Код WinMM: " + add);
                }
                uint start = WaveInStart(input);
                if (start != 0) throw new InvalidOperationException("Не удалось включить микрофон. Код WinMM: " + start);

                bool speechStarted = false;
                int quietMilliseconds = 0;
                int chunkMilliseconds = Math.Max(1, (int)(BufferBytes * 1000.0 / (selectedRate * 2)));
                DateTime deadline = DateTime.UtcNow.AddSeconds(maximumSeconds);
                while (DateTime.UtcNow < deadline && (stopRequested == null || !stopRequested()) &&
                    (!speechStarted || quietMilliseconds < 1200))
                {
                    uint wait = WaitForSingleObject(eventHandle, 250);
                    if (wait != WaitObject0 && wait != WaitTimeout) break;
                    if (wait == WaitTimeout) continue;

                    for (int i = 0; i < headers.Count; i++)
                    {
                        WaveHeader h = (WaveHeader)Marshal.PtrToStructure(headers[i], typeof(WaveHeader));
                        if ((h.dwFlags & HeaderDone) == 0 || h.dwBytesRecorded == 0) continue;
                        int bytesRecorded = (int)Math.Min(h.dwBytesRecorded, h.dwBufferLength);
                        byte[] chunk = new byte[bytesRecorded];
                        Marshal.Copy(h.lpData, chunk, 0, bytesRecorded);
                        audio.Write(chunk, 0, chunk.Length);
                        if (levelCallback != null)
                        {
                            try { levelCallback(GetRms(chunk)); } catch { }
                        }
                        // Громкость сама по себе больше не запускает распознавание:
                        // музыка остаётся слышна микрофону, но её энергетические пики
                        // не должны автоматически считаться началом фразы.
                        bool speechLike = LooksLikeSpeech(chunk, selectedRate);
                        if (speechLike)
                        {
                            speechStarted = true;
                            quietMilliseconds = 0;
                        }
                        else if (speechStarted)
                        {
                            // Считаем паузу по отсутствию речеподобных кадров, а не по
                            // общей громкости: фоновая музыка не удерживает запись открытой.
                            quietMilliseconds += chunkMilliseconds;
                        }

                        // Не изменяем WAVEHDR.dwFlags и не переписываем всю структуру.
                        // Флаги WHDR_PREPARED / WHDR_DONE / WHDR_INQUEUE принадлежат WinMM.
                        // После waveInPrepareHeader заголовок остаётся prepared до
                        // waveInUnprepareHeader. Для повторной постановки передаём
                        // тот же самый указатель, не сбрасывая dwFlags вручную.
                        if ((stopRequested == null || !stopRequested()) && DateTime.UtcNow < deadline && quietMilliseconds < 1200)
                        {
                            uint add = WaveInAddBuffer(input, headers[i], headerSize);
                            if (add != 0)
                            {
                                WaveHeader current = (WaveHeader)Marshal.PtrToStructure(headers[i], typeof(WaveHeader));
                                throw new InvalidOperationException(
                                    "Ошибка повторного добавления аудиобуфера. Код WinMM: " + add +
                                    "; dwFlags=0x" + current.dwFlags.ToString("X8") +
                                    "; WHDR_PREPARED=" + ((current.dwFlags & 2) != 0 ? "да" : "нет") +
                                    "; WHDR_DONE=" + ((current.dwFlags & 1) != 0 ? "да" : "нет"));
                            }
                        }
                    }
                }
                sampleRate = selectedRate;
                return audio.ToArray();
            }
            finally
            {
                if (input != IntPtr.Zero)
                {
                    try { WaveInStop(input); } catch { }
                    try { WaveInReset(input); } catch { }
                    uint headerSize = (uint)Marshal.SizeOf(typeof(WaveHeader));
                    for (int i = 0; i < preparedHeaders.Count; i++)
                    {
                        try { WaveInUnprepareHeader(input, preparedHeaders[i], headerSize); } catch { }
                    }
                    for (int i = 0; i < headers.Count; i++)
                    {
                        try { Marshal.FreeHGlobal(headers[i]); } catch { }
                        try { Marshal.FreeHGlobal(buffers[i]); } catch { }
                    }
                    try { WaveInClose(input); } catch { }
                }
                else
                {
                    for (int i = 0; i < headers.Count; i++)
                    {
                        try { Marshal.FreeHGlobal(headers[i]); } catch { }
                        try { Marshal.FreeHGlobal(buffers[i]); } catch { }
                    }
                }
                if (eventHandle != IntPtr.Zero) CloseHandle(eventHandle);
                audio.Dispose();
            }
        }

        // Предварительный лёгкий VAD для слабого CPU (Core 2 Duo / Windows 7).
        // Это эвристика по коротким кадрам: RMS + частота переходов через ноль.
        // Она не меняет сигнал и не регулирует громкость микрофона.
        public static bool ContainsSpeech(byte[] audio, int sampleRate)
        {
            return LooksLikeSpeech(audio, sampleRate);
        }

        private static bool LooksLikeSpeech(byte[] audio, int sampleRate)
        {
            if (audio == null || audio.Length < 2 || sampleRate <= 0) return false;

            int samplesPerFrame = Math.Max(80, sampleRate / 50); // около 20 мс
            int totalSamples = audio.Length / 2;
            int activeFrames = 0;
            int speechLikeFrames = 0;
            int evaluatedFrames = 0;

            for (int offset = 0; offset + 1 < totalSamples; offset += samplesPerFrame)
            {
                int count = Math.Min(samplesPerFrame, totalSamples - offset);
                if (count < samplesPerFrame / 2) continue;

                double sumSquares = 0;
                int crossings = 0;
                short previous = BitConverter.ToInt16(audio, offset * 2);
                for (int i = 0; i < count; i++)
                {
                    short sample = BitConverter.ToInt16(audio, (offset + i) * 2);
                    sumSquares += (double)sample * sample;
                    if ((sample >= 0 && previous < 0) || (sample < 0 && previous >= 0)) crossings++;
                    previous = sample;
                }

                double rms = Math.Sqrt(sumSquares / count);
                double zeroCrossingRate = count > 1 ? crossings / (double)(count - 1) : 0;
                evaluatedFrames++;
                if (rms >= SpeechPresenceRms) activeFrames++;

                // Речь обычно имеет не только энергию, но и характерную смену
                // voiced/unvoiced кадров. Границы широкие, чтобы не отрезать тихий голос.
                if (rms >= SpeechPresenceRms && zeroCrossingRate >= 0.0015 && zeroCrossingRate <= 0.48)
                    speechLikeFrames++;

            }

            if (evaluatedFrames == 0) return false;
            // Для коротких WinMM-буферов нужны минимум два подходящих кадра.
            // Для длинной записи дополнительно требуем, чтобы подходящие кадры
            // составляли заметную долю активного звука.
            int required = evaluatedFrames <= 5 ? 1 : Math.Max(2, (int)Math.Ceiling(evaluatedFrames * 0.08));
            return speechLikeFrames >= required && activeFrames >= required;
        }

        public static double GetRms(byte[] audio)
        {
            if (audio == null || audio.Length < 2) return 0;
            double sum = 0;
            int count = 0;
            for (int i = 0; i + 1 < audio.Length; i += 2)
            {
                short sample = BitConverter.ToInt16(audio, i);
                sum += (double)sample * sample;
                count++;
            }
            return count == 0 ? 0 : Math.Sqrt(sum / count);
        }

        public static byte[] ResampleTo16k(byte[] input, int sourceRate)
        {
            if (input == null || input.Length < 2) return new byte[0];
            if (sourceRate == 16000) return input;
            int sourceSamples = input.Length / 2;
            int targetSamples = (int)(sourceSamples * (16000.0 / sourceRate));
            byte[] output = new byte[targetSamples * 2];
            for (int i = 0; i < targetSamples; i++)
            {
                double sourcePosition = i * (double)sourceRate / 16000.0;
                int left = (int)sourcePosition;
                int right = Math.Min(sourceSamples - 1, left + 1);
                double fraction = sourcePosition - left;
                short a = BitConverter.ToInt16(input, left * 2);
                short b = BitConverter.ToInt16(input, right * 2);
                short value = (short)Math.Max(Int16.MinValue, Math.Min(Int16.MaxValue, a + (b - a) * fraction));
                byte[] bytes = BitConverter.GetBytes(value);
                output[i * 2] = bytes[0];
                output[i * 2 + 1] = bytes[1];
            }
            return output;
        }

        private static double CalculateRms(byte[] audio)
        {
            if (audio == null || audio.Length < 2) return 0;
            double sum = 0;
            int count = 0;
            for (int i = 0; i + 1 < audio.Length; i += 2)
            {
                short sample = BitConverter.ToInt16(audio, i);
                sum += (double)sample * sample;
                count++;
            }
            return count == 0 ? 0 : Math.Sqrt(sum / count);
        }
    }
}
