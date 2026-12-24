using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Speech.Synthesis;

namespace JarvisDesktop
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось запустить JARVIS Desktop.\r\n" + ex.Message,
                    "JARVIS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    internal sealed class MainForm : Form
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageNative(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);
        private const string DefaultKoboldUrl = "http://127.0.0.1:5001/v1/chat/completions";
        private const int DefaultTimeoutMs = 600000;
        private const int DefaultMaxTokens = 64;
        private const int DefaultHistoryMessages = 8;
        private const int MaximumMemoryItems = 50;
        private const string RhVoiceDownloadPage = "https://rhvoice.org/ru-voices/";

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly Color BackgroundColor = Color.FromArgb(10, 17, 28);
        private static readonly Color PanelColor = Color.FromArgb(17, 29, 45);
        private static readonly Color AccentColor = Color.FromArgb(74, 190, 232);
        private static readonly Color MutedColor = Color.FromArgb(148, 169, 193);

        private string koboldUrl = DefaultKoboldUrl;
        private string apiKey = "";
        private int requestTimeoutMs = DefaultTimeoutMs;
        private int maxTokens = DefaultMaxTokens;
        private int historyMessages = DefaultHistoryMessages;
        // Ограниченный список стандартных приложений запускается без окна подтверждения.
        private bool autoRunNotepad = true;

        // Голосовой ввод Vosk. По умолчанию выбираем USB-микрофон SHUNCCM.
        private string preferredMicrophoneName = "SHUNCCM";
        // Индекс нужен, потому что две USB-камеры могут иметь одинаковое имя микрофона SHUNCCM.
        private int preferredMicrophoneIndex = -1;
        private Button microphoneButton;
        private Button wakeButton;
        private volatile bool voiceStopRequested;
        private volatile bool voiceRecording;
        private Thread voiceThread;
        private volatile bool wakeListening;
        private volatile bool wakeStopRequested;
        private volatile bool wakeCommandPending;
        private readonly object deferredVoiceLock = new object();
        private readonly Queue<KeyValuePair<string, string>> deferredVoiceCommands =
            new Queue<KeyValuePair<string, string>>();
        private volatile int speechOutputGeneration;
        private Thread wakeThread;
        private bool wakeWordEnabled = true;
        private DateTime wakeArmedUntilUtc = DateTime.MinValue;
        private bool wakeArmedWeakAlias;
        private IntPtr voskModelHandle = IntPtr.Zero;
        private readonly object voskModelLock = new object();
        private readonly SoundEventDetector soundEventDetector = new SoundEventDetector();
        private Panel soundMonitorPanel;
        private System.Windows.Forms.Timer soundMonitorTimer;
        private volatile float soundMonitorLevel;
        private readonly object pendingSoundLock = new object();
        private byte[] pendingSoundSample;
        private int pendingSoundSampleRate;
        private bool waitingForSoundLabel;


        // Локальный синтез речи через SAPI 5 (RHVoice). Никакие аудиоданные
        // не отправляются в интернет; используется установленный в Windows голос.
        private SpeechSynthesizer speechSynthesizer;
        private bool speechEnabled = true;
        private string preferredVoiceName = "Aleksandr-HQ";
        private int speechRate = 2;
        private int speechVolume = 100;
        private bool speechAvailable;
        private string activeVoiceName = "";
        private volatile bool assistantSpeaking;

        private readonly List<Dictionary<string, string>> history = new List<Dictionary<string, string>>();
        // Долговременная память: явные заметки и высокоуверенно распознанные устойчивые предпочтения.
        // Файл находится в профиле пользователя Windows и не отправляется в интернет.
        private readonly List<Dictionary<string, string>> longTermMemory = new List<Dictionary<string, string>>();
        private Button memoryButton;
        private readonly string systemPrompt =
            "Ты JARVIS — локальный компьютерный помощник. Общайся на русском языке, спокойно, " +
            "интеллигентно, сдержанно и с лёгкой иронией. Учитывай долговременную память пользователя, " +
            "не проси повторять уже сохранённые предпочтения. Все личные факты в памяти относятся к пользователю, а не к тебе. " +
            "Не приписывай сведения пользователя себе, не меняй лицо факта и не изменяй точные числа, имена или количества. " +
            "При вопросах о точных личных фактах опирайся на сохранённую память; если факта нет, прямо скажи, что не знаешь. Ты работаешь на Windows 7. " +
            "Ты слышишь обычную речь постоянно, но не каждая фраза обращена к тебе. Не перебивай разговоры: отвечай, когда пользователь задаёт вопрос, просит помощи, обращается к тебе или явно приглашает участвовать. Если вмешиваться не нужно, верни только маркер JARVIS_SILENT: true без пояснений. Маркер [JARVIS_SILENT] в истории означает, что ты намеренно не вмешивался. " +
            "Ты можешь предложить только следующие безопасные действия: открыть Блокнот (open_notepad), " +
            "Калькулятор (open_calculator), папку Документы (open_documents), Paint (open_paint), " +
            "Диспетчер задач (open_task_manager), Проводник (open_explorer), браузер (open_browser), папку Загрузки (open_downloads), рабочий стол (open_desktop). Никогда не придумывай другие действия. " +
            "Если пользователь просит одно из этих действий, кратко ответь естественным языком, " +
            "а затем добавь отдельной строкой точный маркер вида JARVIS_ACTION: {\"action\":\"open_notepad\"}. " +
            "Подставляй только одно из девяти точных имён действий. Если запрос не относится к списку, " +
            "просто ответь текстом и не добавляй маркер. Не генерируй команды Windows, PowerShell, BAT, " +
            "скрипты, пути для запуска или произвольный код. Для обычной просьбы открыть Блокнот не задавай " +
            "уточняющих вопросов, если пользователь явно назвал Блокнот. Блокнот запускается без диалога " +
            "подтверждения. Стандартные приложения из белого списка запускаются сразу после однозначной просьбы пользователя, без уточнения и без ожидания генерации. Не утверждай, что действие уже выполнено, пока приложение его не запустило.";

        private RichTextBox chatBox;
        private TextBox inputBox;
        private Button sendButton;
        private Button checkButton;
        private Button settingsButton;
        private Label statusLabel;
        private Label statusLamp;
        private Label typingLabel;
        private Label dashboardConnectionLabel;
        private Label dashboardMemoryLabel;
        private Label dashboardVoiceLabel;
        private Button voiceButton;
        private Button testVoiceButton;
        private volatile bool busy;
        private OrbitalVisualizer orbVisualizer;
        private DisciplineTracker disciplineTracker;
        private System.Windows.Forms.Timer disciplineTimer;

        // История скрыта по умолчанию. Узкая зона слева раскрывает её при наведении.
        // Поле ввода остаётся постоянно видимым внизу окна.
        private Panel chatPanel;
        private Panel chatRevealZone;
        private System.Windows.Forms.Timer chatAutoHideTimer;
        private DateTime chatHideAfterUtc = DateTime.MinValue;

        public MainForm()
        {
            Json.MaxJsonLength = 1024 * 1024;
            LoadConfig();
            LoadMemory();
            LoadConversationHistory();
            BuildWindow();
            RestoreConversationView();
            // Запускаем локальный трекер дисциплины после создания интерфейса.
            disciplineTracker = new DisciplineTracker(this);
            disciplineTracker.Start();
            InitializeSpeech();
            AddMessage("JARVIS", "Здравствуйте. Я готов к работе. Постоянное локальное прослушивание можно включить внизу окна; имя «Джарвис» для обращения больше не обязательно.", AccentColor);
            if (!speechAvailable)
                AddMessage("СИСТЕМА", "Локальный русский голос не найден. Установите RHVoice для SAPI 5; инструкция находится в VOICE_SETUP_RU.md.", MutedColor);
            Shown += delegate
            {
                CheckModelAsync();
                if (wakeWordEnabled)
                    BeginInvoke(new Action(StartWakeWordListening));
            };
        }

        private void BuildWindow()
        {
            Text = "J.A.R.V.I.S. — Orbital Glass Core 0.5.5";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = FormWindowState.Normal;
            Size = new Size(1160, 800);
            MinimumSize = new Size(1024, 640);
            BackColor = BackgroundColor;
            ForeColor = Color.FromArgb(230, 239, 249);
            Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            DoubleBuffered = true;

            // Минималистичная компоновка без боковых панелей:
            // верхняя строка состояния, центральная орбитальная сцена,
            // прокручиваемая история и нижняя строка ввода.
            TableLayoutPanel shell = new TableLayoutPanel();
            shell.Dock = DockStyle.Fill;
            shell.Margin = new Padding(0);
            shell.Padding = new Padding(0);
            shell.ColumnCount = 1;
            shell.RowCount = 3;
            shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 62F));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 104F));
            Controls.Add(shell);

            // Верхняя строка: название, состояние локального ядра и основные действия.
            Panel header = new Panel();
            header.Dock = DockStyle.Fill;
            header.BackColor = Color.FromArgb(7, 19, 33);
            header.Padding = new Padding(18, 5, 12, 5);
            shell.Controls.Add(header, 0, 0);

            Label brand = new Label();
            brand.Text = "J.A.R.V.I.S.";
            brand.ForeColor = Color.FromArgb(104, 222, 247);
            brand.Font = new Font("Segoe UI Light", 20F, FontStyle.Regular);
            brand.AutoSize = true;
            brand.Location = new Point(16, 7);
            header.Controls.Add(brand);

            Label brandSub = new Label();
            brandSub.Text = "LOCAL INTELLIGENCE";
            brandSub.ForeColor = Color.FromArgb(123, 160, 188);
            brandSub.Font = new Font("Segoe UI", 7F, FontStyle.Bold);
            brandSub.AutoSize = true;
            brandSub.Location = new Point(20, 39);
            header.Controls.Add(brandSub);

            statusLamp = new Label();
            statusLamp.Text = "●";
            statusLamp.ForeColor = Color.FromArgb(211, 154, 60);
            statusLamp.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
            statusLamp.AutoSize = true;
            statusLamp.Location = new Point(174, 21);
            header.Controls.Add(statusLamp);

            statusLabel = new Label();
            statusLabel.Text = "Проверка KoboldCPP…";
            statusLabel.ForeColor = MutedColor;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.AutoSize = false;
            statusLabel.Location = new Point(194, 16);
            statusLabel.Size = new Size(112, 30);
            header.Controls.Add(statusLabel);

            dashboardMemoryLabel = new Label();
            dashboardMemoryLabel.Text = "ПАМЯТЬ  " + longTermMemory.Count;
            dashboardMemoryLabel.ForeColor = Color.FromArgb(124, 192, 218);
            dashboardMemoryLabel.Font = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            dashboardMemoryLabel.AutoSize = false;
            dashboardMemoryLabel.TextAlign = ContentAlignment.MiddleLeft;
            dashboardMemoryLabel.Location = new Point(310, 17);
            dashboardMemoryLabel.Size = new Size(72, 28);
            header.Controls.Add(dashboardMemoryLabel);

            dashboardVoiceLabel = new Label();
            dashboardVoiceLabel.Text = speechAvailable ? "ГОЛОС  ONLINE" : "ГОЛОС  OFFLINE";
            dashboardVoiceLabel.ForeColor = speechAvailable ? Color.FromArgb(91, 210, 170) : Color.FromArgb(193, 143, 143);
            dashboardVoiceLabel.Font = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            dashboardVoiceLabel.AutoSize = false;
            dashboardVoiceLabel.TextAlign = ContentAlignment.MiddleLeft;
            dashboardVoiceLabel.Location = new Point(388, 17);
            dashboardVoiceLabel.Size = new Size(94, 28);
            header.Controls.Add(dashboardVoiceLabel);

            FlowLayoutPanel headerActions = new FlowLayoutPanel();
            headerActions.Dock = DockStyle.Right;
            headerActions.Width = 280;
            headerActions.FlowDirection = FlowDirection.RightToLeft;
            headerActions.WrapContents = false;
            headerActions.Padding = new Padding(0, 9, 0, 0);
            headerActions.Margin = new Padding(0);
            headerActions.BackColor = header.BackColor;
            header.Controls.Add(headerActions);

            Button disciplineButton = MakeButton("★  Дисциплина", Color.FromArgb(35, 91, 75), 126);
            disciplineButton.Height = 34;
            disciplineButton.Click += delegate
            {
                Log("Нажата кнопка Дисциплина.");
                try
                {
                    if (disciplineTracker == null)
                        throw new InvalidOperationException("Трекер дисциплины ещё не создан.");
                    disciplineTracker.ShowCalendar();
                    SetStatus("Календарь дисциплины открыт", true, false);
                }
                catch (Exception ex)
                {
                    Log("Ошибка кнопки Дисциплина: " + ex);
                    MessageBox.Show(this, "Не удалось открыть календарь дисциплины:\r\n" + ex.Message,
                        "JARVIS — Дисциплина", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            headerActions.Controls.Add(disciplineButton);

            settingsButton = MakeButton("⚙  Настройки", Color.FromArgb(31, 54, 78), 126);
            settingsButton.Height = 34;
            settingsButton.Click += delegate { OpenSettings(); };
            headerActions.Controls.Add(settingsButton);

            // Центральная сцена: орбитальное ядро занимает весь фон.
            // История диалога постоянно видна поверх центральной сцены.
            Panel stage = new Panel();
            stage.Dock = DockStyle.Fill;
            stage.BackColor = BackgroundColor;
            stage.Padding = new Padding(0);
            shell.Controls.Add(stage, 0, 1);

            orbVisualizer = new OrbitalVisualizer();
            orbVisualizer.Dock = DockStyle.Fill;
            stage.Controls.Add(orbVisualizer);

            soundMonitorPanel = new Panel();
            soundMonitorPanel.Size = new Size(238, 78);
            soundMonitorPanel.Location = new Point(Math.Max(12, stage.ClientSize.Width - 252), 12);
            soundMonitorPanel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            soundMonitorPanel.BackColor = Color.FromArgb(190, 8, 24, 40);
            soundMonitorPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (Pen border = new Pen(Color.FromArgb(65, 132, 174), 1F))
                    e.Graphics.DrawRectangle(border, 0, 0, soundMonitorPanel.Width - 1, soundMonitorPanel.Height - 1);
                using (Font titleFont = new Font("Segoe UI", 7F, FontStyle.Bold))
                using (SolidBrush titleBrush = new SolidBrush(Color.FromArgb(150, 205, 226)))
                    e.Graphics.DrawString("MIC INPUT  /  УРОВЕНЬ ЗВУКА", titleFont, titleBrush, 9, 7);
                double level = Math.Max(0, Math.Min(1, soundMonitorLevel));
                for (int i = 0; i < 28; i++)
                {
                    double wave = level * (0.35 + 0.65 * Math.Abs(Math.Sin(i * 0.72 + DateTime.Now.Millisecond / 180.0)));
                    int h = 4 + (int)(wave * 30);
                    int x = 10 + i * 7;
                    using (Pen bar = new Pen(Color.FromArgb(65 + (int)(level * 150), 66, 190, 225), 3F))
                        e.Graphics.DrawLine(bar, x, 65, x, 65 - h);
                }
            };
            stage.Controls.Add(soundMonitorPanel);
            soundMonitorPanel.BringToFront();
            soundMonitorTimer = new System.Windows.Forms.Timer();
            soundMonitorTimer.Interval = 90;
            soundMonitorTimer.Tick += delegate
            {
                if (soundMonitorPanel != null && !soundMonitorPanel.IsDisposed)
                    soundMonitorPanel.Invalidate();
            };
            soundMonitorTimer.Start();

            chatPanel = new Panel();
            chatPanel.BackColor = Color.FromArgb(7, 18, 33);
            chatPanel.Padding = new Padding(0);
            chatPanel.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            chatPanel.Visible = true;
            stage.Controls.Add(chatPanel);

            TableLayoutPanel chatLayout = new TableLayoutPanel();
            chatLayout.Dock = DockStyle.Fill;
            chatLayout.Margin = new Padding(0);
            chatLayout.Padding = new Padding(0);
            chatLayout.ColumnCount = 1;
            chatLayout.RowCount = 2;
            chatLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            chatLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            chatLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            chatPanel.Controls.Add(chatLayout);

            Panel chatHeader = new Panel();
            chatHeader.Dock = DockStyle.Fill;
            chatHeader.BackColor = Color.FromArgb(10, 27, 45);
            chatLayout.Controls.Add(chatHeader, 0, 0);

            Label chatHint = new Label();
            chatHint.Text = "ИСТОРИЯ ДИАЛОГА  /  J.A.R.V.I.S.";
            chatHint.ForeColor = Color.FromArgb(126, 190, 216);
            chatHint.Font = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            chatHint.AutoSize = true;
            chatHint.Location = new Point(13, 11);
            chatHeader.Controls.Add(chatHint);

            Button scrollBottom = MakeButton("К последнему сообщению", Color.FromArgb(25, 60, 83), 158);
            scrollBottom.Height = 26;
            scrollBottom.Location = new Point(Math.Max(10, chatPanel.ClientSize.Width - 172), 5);
            scrollBottom.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            scrollBottom.Click += delegate { ScrollChatToBottom(); };
            chatHeader.Controls.Add(scrollBottom);
            chatHeader.Resize += delegate
            {
                scrollBottom.Left = Math.Max(10, chatHeader.ClientSize.Width - scrollBottom.Width - 10);
            };

            chatBox = new LeftScrollRichTextBox();
            chatBox.Dock = DockStyle.Fill;
            chatBox.ReadOnly = true;
            chatBox.ScrollBars = RichTextBoxScrollBars.Vertical;
            chatBox.WordWrap = true;
            chatBox.BorderStyle = BorderStyle.None;
            chatBox.BackColor = Color.FromArgb(7, 18, 33);
            chatBox.ForeColor = Color.FromArgb(225, 235, 246);
            chatBox.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            chatBox.DetectUrls = true;
            chatBox.HideSelection = false;
            chatBox.Margin = new Padding(0);
            chatBox.Resize += delegate
            {
                if (chatBox.ClientSize.Width > 20) chatBox.RightMargin = chatBox.ClientSize.Width - 14;
            };
            chatBox.VScroll += delegate { FadeChatHistory(); };
            chatLayout.Controls.Add(chatBox, 0, 1);

            // Скрытая прежняя зона раскрытия оставлена для совместимости старой компоновки.
            chatRevealZone = new Panel();
            chatRevealZone.Visible = false;
            chatRevealZone.BackColor = Color.FromArgb(8, 19, 32);
            chatRevealZone.Size = new Size(18, 90);
            chatRevealZone.Location = new Point(0, 0);
            chatRevealZone.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            chatRevealZone.Cursor = Cursors.Hand;
            chatRevealZone.Paint += delegate(object sender, PaintEventArgs e)
            {
                int mid = chatRevealZone.Width / 2;
                using (Pen line = new Pen(Color.FromArgb(62, 139, 178), 1F))
                    e.Graphics.DrawLine(line, mid, 16, mid, chatRevealZone.Height - 16);
                using (Pen dots = new Pen(Color.FromArgb(95, 104, 203, 236), 1.2F))
                {
                    e.Graphics.DrawEllipse(dots, mid - 2, chatRevealZone.Height / 2 - 11, 4, 4);
                    e.Graphics.DrawEllipse(dots, mid - 2, chatRevealZone.Height / 2 - 2, 4, 4);
                    e.Graphics.DrawEllipse(dots, mid - 2, chatRevealZone.Height / 2 + 7, 4, 4);
                }
            };
            chatRevealZone.MouseEnter += delegate { ShowChatPanel(8); };
            chatRevealZone.MouseLeave += delegate { ScheduleChatPanelHide(700); };
            stage.Controls.Add(chatRevealZone);
            chatRevealZone.BringToFront();

            chatAutoHideTimer = new System.Windows.Forms.Timer();
            chatAutoHideTimer.Interval = 180;
            chatAutoHideTimer.Tick += delegate
            {
                if (chatPanel == null || !chatPanel.Visible)
                {
                    chatAutoHideTimer.Stop();
                    return;
                }
                if (CursorIsOver(chatPanel) || CursorIsOver(chatRevealZone)) return;
                if (DateTime.UtcNow >= chatHideAfterUtc)
                {
                    chatPanel.Visible = true;
                    chatAutoHideTimer.Stop();
                }
            };
            chatPanel.Visible = true;
            chatPanel.BringToFront();

            stage.Resize += delegate
            {
                if (chatPanel != null)
                {
                    int panelWidth = Math.Min(370, Math.Max(300, stage.ClientSize.Width / 3));
                    chatPanel.SetBounds(24, 14, panelWidth, Math.Max(220, stage.ClientSize.Height - 28));
                }
                if (chatRevealZone != null) chatRevealZone.Height = stage.ClientSize.Height;
            };
            int initialChatWidth = Math.Min(370, Math.Max(300, stage.ClientSize.Width / 3));
            chatPanel.SetBounds(24, 14, initialChatWidth, Math.Max(220, stage.ClientSize.Height - 28));
            chatRevealZone.Height = stage.ClientSize.Height;

            // Нижняя строка ввода.
            Panel composer = new Panel();
            composer.Dock = DockStyle.Fill;
            composer.BackColor = Color.FromArgb(6, 16, 29);
            composer.Padding = new Padding(18, 7, 18, 6);
            shell.Controls.Add(composer, 0, 2);

            Label composerTitle = new Label();
            composerTitle.Text = "TALK TO JARVIS  /  ВВЕДИТЕ СООБЩЕНИЕ";
            composerTitle.ForeColor = Color.FromArgb(103, 195, 222);
            composerTitle.Font = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            composerTitle.AutoSize = true;
            composerTitle.Location = new Point(19, 2);
            composer.Controls.Add(composerTitle);

            inputBox = new TextBox();
            inputBox.Multiline = true;
            inputBox.AcceptsReturn = true;
            inputBox.ScrollBars = ScrollBars.Vertical;
            inputBox.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            inputBox.BackColor = Color.FromArgb(12, 29, 46);
            inputBox.ForeColor = Color.White;
            inputBox.BorderStyle = BorderStyle.FixedSingle;
            inputBox.Location = new Point(18, 24);
            inputBox.Anchor = AnchorStyles.Left | AnchorStyles.Top | AnchorStyles.Right | AnchorStyles.Bottom;
            inputBox.Size = new Size(composer.ClientSize.Width - 450, 48);
            inputBox.KeyDown += InputBox_KeyDown;
            composer.Controls.Add(inputBox);

            sendButton = MakeButton("Отправить  ➤", Color.FromArgb(12, 113, 153), 126);
            sendButton.Location = new Point(composer.ClientSize.Width - 144, 24);
            sendButton.Size = new Size(126, 48);
            sendButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            sendButton.Click += delegate { SendMessage(); };
            composer.Controls.Add(sendButton);

            microphoneButton = MakeButton("🎙 Голос", Color.FromArgb(19, 91, 120), 116);
            microphoneButton.Location = new Point(composer.ClientSize.Width - sendButton.Width - 134, 24);
            microphoneButton.Size = new Size(116, 48);
            microphoneButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            microphoneButton.Click += delegate { ToggleVoiceInput(); };
            composer.Controls.Add(microphoneButton);

            wakeButton = MakeButton("Джарвис: СЛУШАЕТ", Color.FromArgb(28, 103, 91), 146);
            wakeButton.Location = new Point(composer.ClientSize.Width - sendButton.Width - microphoneButton.Width - wakeButton.Width - 34, 24);
            wakeButton.Size = new Size(146, 48);
            wakeButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            wakeButton.Click += delegate { ToggleWakeListening(); };
            composer.Controls.Add(wakeButton);

            typingLabel = new Label();
            typingLabel.Text = "Enter — отправить   •   Shift+Enter — новая строка";
            typingLabel.ForeColor = MutedColor;
            typingLabel.Font = new Font("Segoe UI", 7.5F, FontStyle.Regular);
            typingLabel.AutoSize = true;
            typingLabel.Location = new Point(20, 75);
            composer.Controls.Add(typingLabel);

            composer.Resize += delegate
            {
                if (inputBox != null && sendButton != null && wakeButton != null)
                {
                    sendButton.Left = composer.ClientSize.Width - sendButton.Width - 18;
                    microphoneButton.Left = sendButton.Left - microphoneButton.Width - 8;
                    wakeButton.Left = microphoneButton.Left - wakeButton.Width - 8;
                    inputBox.Width = Math.Max(220, wakeButton.Left - inputBox.Left - 10);
                }
            };
            UpdateWakeButton();
        }

        private Button MakeNavButton(string text, bool selected)
        {
            Button button = new Button();
            button.Text = text;
            button.Width = 164;
            button.Height = 40;
            button.Margin = new Padding(0, 3, 0, 5);
            button.TextAlign = ContentAlignment.MiddleLeft;
            button.Padding = new Padding(10, 0, 0, 0);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = selected ? Color.FromArgb(16, 64, 88) : Color.FromArgb(6, 16, 29);
            button.ForeColor = selected ? Color.FromArgb(100, 218, 244) : Color.FromArgb(184, 203, 220);
            button.Font = new Font("Segoe UI", 8.5F, selected ? FontStyle.Bold : FontStyle.Regular);
            button.Cursor = Cursors.Hand;
            return button;
        }

        private Panel CreateDashboardCard(string title)
        {
            Panel card = new Panel();
            card.BackColor = Color.FromArgb(13, 29, 47);
            Label heading = new Label();
            heading.Text = title;
            heading.ForeColor = Color.FromArgb(133, 184, 210);
            heading.Font = new Font("Segoe UI", 7.5F, FontStyle.Bold);
            heading.AutoSize = true;
            heading.Location = new Point(13, 12);
            card.Controls.Add(heading);
            return card;
        }

        private Label CreateDashboardLine(string text, Color color)
        {
            Label label = new Label();
            label.Text = text;
            label.ForeColor = color;
            label.Font = new Font("Segoe UI", 8F, FontStyle.Regular);
            label.AutoSize = false;
            label.Size = new Size(260, 22);
            return label;
        }

        private void AttachChatHoverEvents(Control control)
        {
            if (control == null) return;
            control.MouseEnter += delegate
            {
                if (chatAutoHideTimer != null) chatAutoHideTimer.Stop();
            };
            control.MouseLeave += delegate { ScheduleChatPanelHide(700); };
            foreach (Control child in control.Controls) AttachChatHoverEvents(child);
        }

        private bool CursorIsOver(Control control)
        {
            if (control == null || !control.Visible || control.IsDisposed) return false;
            try { return control.RectangleToScreen(control.ClientRectangle).Contains(Cursor.Position); }
            catch { return false; }
        }

        private void ShowChatPanel(int secondsBeforeAutoHide)
        {
            if (chatPanel == null || chatPanel.IsDisposed) return;
            chatPanel.Visible = true;
            chatPanel.BringToFront();
        }

        private void ScheduleChatPanelHide(int delayMilliseconds)
        {
            // История диалога теперь постоянно видна и не скрывается по таймеру.
        }

        private void FadeChatHistory()
        {
            if (chatBox == null || chatBox.IsDisposed || !chatBox.IsHandleCreated) return;
            try
            {
                int firstVisibleLine = (int)SendMessageNative(chatBox.Handle, 0x00CE, IntPtr.Zero, IntPtr.Zero);
                int savedStart = chatBox.SelectionStart;
                int savedLength = chatBox.SelectionLength;
                string[] lines = chatBox.Lines;
                for (int i = 0; i < lines.Length; i++)
                {
                    int start = chatBox.GetFirstCharIndexFromLine(i);
                    if (start < 0) continue;
                    int length = lines[i].Length;
                    if (i < lines.Length - 1) length++;
                    if (length <= 0) continue;
                    chatBox.Select(start, Math.Min(length, chatBox.TextLength - start));
                    chatBox.SelectionColor = i < firstVisibleLine
                        ? Color.FromArgb(76, 105, 128)
                        : Color.FromArgb(164, 207, 232);
                }
                chatBox.Select(Math.Min(savedStart, chatBox.TextLength), Math.Min(savedLength, Math.Max(0, chatBox.TextLength - savedStart)));
            }
            catch { }
        }

        private void ScrollChatToBottom()
        {
            if (chatBox == null || chatBox.IsDisposed) return;
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.ScrollToCaret();
            chatBox.Focus();
        }

        private void SendQuickCommand(string text)
        {
            if (inputBox == null || busy) return;
            inputBox.Text = text;
            SendMessage();
        }

        private Button MakeButton(string text, Color color, int width)
        {
            Button button = new Button();
            button.Text = text;
            button.Width = width;
            button.Height = 34;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = color;
            button.ForeColor = Color.White;
            button.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            button.Cursor = Cursors.Hand;
            button.Margin = new Padding(5, 0, 5, 0);
            return button;
        }

        private void InputBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && !e.Shift)
            {
                e.SuppressKeyPress = true;
                SendMessage();
            }
        }

        private void AddMessage(string speaker, string text, Color color)
        {
            if (chatBox == null || chatBox.IsDisposed) return;
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.SelectionColor = color;
            chatBox.SelectionFont = new Font("Segoe UI", 9F, FontStyle.Bold);
            chatBox.AppendText(speaker + "\r\n");
            chatBox.SelectionColor = Color.FromArgb(164, 207, 232);
            chatBox.SelectionFont = new Font("Segoe UI", 10F, FontStyle.Regular);
            chatBox.AppendText(text + "\r\n\r\n");
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.ScrollToCaret();
            // История остаётся на экране; старые строки становятся менее контрастными при прокрутке вверх.
            ShowChatPanel(8);
            FadeChatHistory();
            if (dashboardMemoryLabel != null && speaker == "JARVIS")
                dashboardMemoryLabel.Text = "ПАМЯТЬ  " + longTermMemory.Count;
        }

        private void SetStatus(string text, bool ok, bool warning)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string, bool, bool>(SetStatus), text, ok, warning);
                return;
            }
            statusLabel.Text = text;
            statusLamp.ForeColor = ok ? Color.FromArgb(64, 203, 138) : (warning ? Color.FromArgb(211, 154, 60) : Color.FromArgb(210, 91, 91));
            if (dashboardConnectionLabel != null)
            {
                dashboardConnectionLabel.Text = (ok ? "●   " : "●   ") + "KoboldCPP: " + text;
                dashboardConnectionLabel.ForeColor = ok ? Color.FromArgb(90, 210, 160) : (warning ? Color.FromArgb(211, 174, 93) : Color.FromArgb(220, 112, 112));
            }
        }

        private void Log(string text)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "jarvis.log");
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        private void CheckModelAsync()
        {
            if (checkButton != null) checkButton.Enabled = false;
            SetStatus("Проверка KoboldCPP…", false, true);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(GetModelsUrl());
                    request.Method = "GET";
                    request.Timeout = 7000;
                    request.ReadWriteTimeout = 7000;
                    request.Proxy = null;
                    AddApiKey(request);
                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        reader.ReadToEnd();
                    }
                }
                catch (Exception ex) { error = ex.Message; Log("Проверка подключения: " + ex.GetType().Name + ": " + ex.Message); }

                if (IsDisposed) return;
                BeginInvoke(new Action(delegate
                {
                    checkButton.Enabled = true;
                    if (error == null)
                    {
                        SetStatus("KoboldCPP подключён", true, false);
                        AddMessage("СИСТЕМА", "Связь с KoboldCPP установлена. Генерация проверяется при отправке сообщения.", MutedColor);
                    }
                    else
                    {
                        SetStatus("Нет связи с KoboldCPP", false, false);
                        AddMessage("ОШИБКА", "Не удалось подключиться к " + GetModelsUrl() + "\r\n" + error, Color.FromArgb(255, 150, 140));
                    }
                }));
            });
        }

        private string GetModelsUrl()
        {
            const string suffix = "/v1/chat/completions";
            if (koboldUrl.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return koboldUrl.Substring(0, koboldUrl.Length - "/chat/completions".Length) + "/models";
            return "http://127.0.0.1:5001/v1/models";
        }

        private bool TryHandleDisciplineCommand(string request, out string reply)
        {
            reply = "";
            if (String.IsNullOrWhiteSpace(request)) return false;
            string normalized = request.ToLowerInvariant();
            normalized = Regex.Replace(normalized, "[^а-яёa-z0-9 ]", " ");
            normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
            string[] intent = { "открой", "открыть", "покажи", "показать", "запусти", "посмотреть", "глянуть" };
            string[] topics = { "дисциплин", "календар", "расписан", "занят", "дела", "задач" };
            bool hasIntent = false;
            bool hasTopic = false;
            foreach (string word in intent) if (normalized.Contains(word)) { hasIntent = true; break; }
            foreach (string word in topics) if (normalized.Contains(word)) { hasTopic = true; break; }
            if (!hasIntent || !hasTopic) return false;
            if (disciplineTracker == null)
            {
                reply = "Трекер дисциплины пока не готов. Попробуйте нажать кнопку позже.";
                return true;
            }
            try
            {
                disciplineTracker.ShowCalendar();
                reply = "Открываю календарь дисциплины.";
                Log("Голосовая/текстовая команда календаря дисциплины обработана локально: " + request);
            }
            catch (Exception ex)
            {
                reply = "Не удалось открыть календарь дисциплины: " + ex.Message;
                Log("Ошибка открытия календаря дисциплины: " + ex);
            }
            return true;
        }
        private void UpdateSoundMonitor(double rms)
        {
            soundMonitorLevel = (float)Math.Max(0, Math.Min(1, rms / 1800.0));
        }

        private void SavePendingSoundSample(string label)
        {
            byte[] sample;
            int rate;
            lock (pendingSoundLock)
            {
                sample = pendingSoundSample;
                rate = pendingSoundSampleRate;
                pendingSoundSample = null;
                waitingForSoundLabel = false;
            }
            if (sample == null || sample.Length < 2 || rate <= 0)
                throw new InvalidOperationException("Аудиофрагмент не найден. Дождитесь следующего обнаруженного звука.");
            string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sound-library");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            string safe = Regex.Replace(label.Trim(), @"[^а-яА-ЯёЁa-zA-Z0-9 _-]", "");
            safe = Regex.Replace(safe, @"\s+", "_").Trim('_');
            if (safe.Length > 40) safe = safe.Substring(0, 40);
            if (safe.Length == 0) safe = "sound";
            string baseName = safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string wavPath = Path.Combine(folder, baseName + ".wav");
            string infoPath = Path.Combine(folder, baseName + ".txt");
            using (FileStream stream = new FileStream(wavPath, FileMode.CreateNew, FileAccess.Write))
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                writer.Write(36 + sample.Length);
                writer.Write(Encoding.ASCII.GetBytes("WAVE"));
                writer.Write(Encoding.ASCII.GetBytes("fmt "));
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(rate);
                writer.Write(rate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(Encoding.ASCII.GetBytes("data"));
                writer.Write(sample.Length);
                writer.Write(sample);
            }
            File.WriteAllText(infoPath, "Название: " + label.Trim() + Environment.NewLine +
                "Дата: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
                "Частота: " + rate + " Hz" + Environment.NewLine, Encoding.UTF8);
            Log("Сохранён пример звука: " + wavPath);
        }

        private void SendMessage()
        {
            string text = inputBox.Text.Trim();
            if (busy || text.Length == 0) return;

            string speechControlReply;
            if (TryHandleSpeechControl(text, out speechControlReply))
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                AddMessage("JARVIS", speechControlReply, AccentColor);
                if (speechEnabled) SpeakReply(speechControlReply);
                AddToConversationHistory("user", text);
                AddToConversationHistory("assistant", speechControlReply);
                SetStatus(speechEnabled ? "Голосовой вывод включён" : "Тихий режим", true, false);
                return;
            }

            bool saveSoundLabel = false;
            lock (pendingSoundLock) saveSoundLabel = waitingForSoundLabel;
            if (saveSoundLabel)
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                try
                {
                    SavePendingSoundSample(text);
                    string savedReply = "Понял. Сохранил пример звука «" + text + "» в локальную библиотеку звуков.";
                    AddMessage("JARVIS", savedReply, AccentColor);
                    SpeakReply(savedReply);
                    AddToConversationHistory("user", text);
                    AddToConversationHistory("assistant", savedReply);
                }
                catch (Exception ex)
                {
                    string errorReply = "Не удалось сохранить пример звука: " + ex.Message;
                    AddMessage("JARVIS", errorReply, Color.FromArgb(235, 150, 130));
                    Log(errorReply);
                }
                return;
            }

                        string disciplineReply;
            if (TryHandleDisciplineCommand(text, out disciplineReply))
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                AddMessage("JARVIS", disciplineReply, AccentColor);
                SpeakReply(disciplineReply);
                AddToConversationHistory("user", text);
                AddToConversationHistory("assistant", disciplineReply);
                SetStatus("Календарь дисциплины", true, false);
                return;
            }
// Однозначные просьбы открыть разрешённые стандартные приложения
            // обрабатываются локально: не ждём Qwen2 и не показываем подтверждение.
            List<Dictionary<string, string>> directRequest = new List<Dictionary<string, string>>();
            directRequest.Add(new Dictionary<string, string> { { "role", "user" }, { "content", text } });
            string directAction = DetectAllowedActionFromUserRequest(directRequest);
            if (!String.IsNullOrEmpty(directAction))
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                string directReply = GetDirectActionReply(directAction);
                AddMessage("JARVIS", directReply, AccentColor);
                SpeakReply(directReply);
                AddToConversationHistory("user", text);
                AddToConversationHistory("assistant", directReply);
                ConfirmAndExecute(directAction);
                SetStatus("Команда выполнена", true, false);
                Log("Быстрая команда " + directAction + " обработана локально без KoboldCPP.");
                return;
            }

            // Команды памяти обрабатываются локально, без запроса к KoboldCPP.
            string memoryReply;
            if (TryHandleMemoryInput(text, out memoryReply))
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                AddMessage("JARVIS", memoryReply, AccentColor);
                SpeakReply(memoryReply);
                AddToConversationHistory("user", text);
                AddToConversationHistory("assistant", memoryReply);
                SetStatus("Память обновлена", true, false);
                Log("Локальная команда памяти обработана без KoboldCPP.");
                return;
            }

            // Короткие бытовые запросы обрабатываются локально. Это исключает
            // медленную генерацию Qwen2 для приветствий, благодарности, времени,
            // даты и статуса помощника на старом Core 2 Duo.
            string fastReply;
            if (TryHandleFastConversation(text, out fastReply))
            {
                AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
                inputBox.Clear();
                AddMessage("JARVIS", fastReply, AccentColor);
                SpeakReply(fastReply);
                AddToConversationHistory("user", text);
                AddToConversationHistory("assistant", fastReply);
                SetStatus("Готов к работе", true, false);
                Log("Быстрый локальный ответ: запрос обработан без KoboldCPP.");
                return;
            }

            busy = true;
            SetOrbThinking(true);
            sendButton.Enabled = false;
            inputBox.Enabled = false;
            AddMessage("ВЫ", text, Color.FromArgb(114, 202, 242));
            inputBox.Clear();
            SetStatus("JARVIS формирует ответ…", false, true);
            AddToConversationHistory("user", text);

            List<Dictionary<string, string>> historySnapshot = new List<Dictionary<string, string>>();
            int start = Math.Max(0, history.Count - historyMessages);
            for (int i = start; i < history.Count; i++)
            {
                Dictionary<string, string> item = new Dictionary<string, string>();
                item["role"] = history[i]["role"];
                item["content"] = history[i]["content"];
                historySnapshot.Add(item);
            }

            ThreadPool.QueueUserWorkItem(delegate
            {
                string reply = null;
                string action = "";
                string error = null;
                try { reply = AskKobold(historySnapshot, out action); }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Log("Ошибка запроса к KoboldCPP: " + ex.GetType().Name + ": " + ex.Message);
                }

                if (IsDisposed) return;
                BeginInvoke(new Action(delegate
                {
                    busy = false;
                    SetOrbThinking(false);
                    sendButton.Enabled = true;
                    inputBox.Enabled = true;
                    inputBox.Focus();
                    if (error == null)
                    {
                        if (!String.IsNullOrWhiteSpace(reply))
                        {
                            AddMessage("JARVIS", reply, AccentColor);
                            SpeakReply(reply);
                            AddToConversationHistory("assistant", reply);
                        }
                        else
                        {
                            AddToConversationHistory("assistant", "[JARVIS_SILENT]");
                            Log("JARVIS решил не вмешиваться в услышанный разговор.");
                        }
                        SetStatus("Готов к работе", true, false);
                        if (!String.IsNullOrEmpty(action)) ConfirmAndExecute(action);
                        ProcessDeferredVoiceCommands();
                    }
                    else
                    {
                        AddMessage("ОШИБКА", error, Color.FromArgb(255, 150, 140));
                        SetStatus("Ошибка генерации", false, false);
                        ProcessDeferredVoiceCommands();
                    }
                }));
            });
        }

        private string AskKobold(List<Dictionary<string, string>> chatHistory, out string action)
        {
            action = "";
            List<object> messages = new List<object>();
            messages.Add(new Dictionary<string, object> { { "role", "system" }, { "content", BuildSystemPromptWithMemory() } });
            for (int i = 0; i < chatHistory.Count; i++)
            {
                messages.Add(new Dictionary<string, object> {
                    { "role", chatHistory[i]["role"] }, { "content", chatHistory[i]["content"] }
                });
            }

            Dictionary<string, object> payload = new Dictionary<string, object>();
            payload["model"] = "local-model";
            payload["messages"] = messages.ToArray();
            payload["temperature"] = 0.35;
            payload["max_tokens"] = maxTokens;
            payload["stream"] = false;

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(koboldUrl);
            request.Method = "POST";
            request.ContentType = "application/json; charset=utf-8";
            request.Timeout = requestTimeoutMs;
            request.ReadWriteTimeout = requestTimeoutMs;
            request.Proxy = null;
            AddApiKey(request);

            byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(payload));
            request.ContentLength = data.Length;
            using (Stream stream = request.GetRequestStream()) stream.Write(data, 0, data.Length);

            string responseText;
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                responseText = reader.ReadToEnd();

            Dictionary<string, object> result = Json.Deserialize<Dictionary<string, object>>(responseText);
            string rawReply = ExtractReply(result);
            if (String.IsNullOrWhiteSpace(rawReply)) return "";
            if (Regex.IsMatch(rawReply, @"(?im)^\s*JARVIS_SILENT\s*:\s*true\s*$")) return "";

            // Маленькие локальные модели не всегда добавляют служебный маркер JARVIS_ACTION.
            // Поэтому сначала проверяем последнюю просьбу пользователя по ограниченному списку
            // безопасных действий. Это не исполняет текст модели как код: разрешены только
            // перечисленные ниже стандартные приложения запускаются без подтверждения.
            string requestedAction = DetectAllowedActionFromUserRequest(chatHistory);
            // Не исполняем действия только по инициативе модели: требуется явная
            // команда пользователя, распознанная локальным ограниченным анализатором.
            action = requestedAction;
            if (!String.IsNullOrEmpty(action))
                Log("Разрешённое действие определено локально по просьбе пользователя: " + action);

            string cleanReply = Regex.Replace(rawReply, @"(?is)\s*JARVIS_ACTION\s*:\s*\{.*?\}\s*", " ").Trim();
            if (String.IsNullOrWhiteSpace(cleanReply)) cleanReply = "Команда распознана, но текстовый ответ модели отсутствует.";

            // Небольшие модели иногда отвечают встречным вопросом даже на однозначную
            // просьбу открыть Блокнот. При включённом быстром запуске используем
            // короткую однозначную реплику, чтобы не вводить пользователя в заблуждение.
            if (action == "open_notepad")
                cleanReply = "Разумеется. Открываю Блокнот.";

            return cleanReply;
        }

        private string ConversationHistoryPath()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(root)) root = AppDomain.CurrentDomain.BaseDirectory;
            string folder = Path.Combine(root, "JARVIS");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            return Path.Combine(folder, "conversation_history.jsonl");
        }

        private void LoadConversationHistory()
        {
            try
            {
                string path = ConversationHistoryPath();
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                int start = Math.Max(0, lines.Length - 200);
                for (int i = start; i < lines.Length; i++)
                {
                    try
                    {
                        Dictionary<string, string> item = Json.Deserialize<Dictionary<string, string>>(lines[i]);
                        if (item != null && item.ContainsKey("role") && item.ContainsKey("content"))
                            history.Add(item);
                    }
                    catch { }
                }
                Log("Загружено сообщений локальной истории: " + history.Count);
            }
            catch (Exception ex) { Log("Не удалось загрузить историю диалога: " + ex.Message); }
        }

        private void RestoreConversationView()
        {
            int start = Math.Max(0, history.Count - 24);
            for (int i = start; i < history.Count; i++)
            {
                string role = GetMemoryField(history[i], "role");
                string content = GetMemoryField(history[i], "content");
                if (content == "[JARVIS_SILENT]") continue;
                AddMessage(role == "user" ? "ВЫ" : "JARVIS", content,
                    role == "user" ? Color.FromArgb(114, 202, 242) : AccentColor);
            }
        }

        private void AddToConversationHistory(string role, string content)
        {
            Dictionary<string, string> item = new Dictionary<string, string>();
            item["role"] = role;
            item["content"] = content;
            history.Add(item);
            while (history.Count > 200) history.RemoveAt(0);
            try
            {
                File.AppendAllText(ConversationHistoryPath(), Json.Serialize(item) + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch (Exception ex) { Log("Не удалось сохранить сообщение истории: " + ex.Message); }
        }

        private string BuildSystemPromptWithMemory()
        {
            StringBuilder builder = new StringBuilder(systemPrompt);
            if (longTermMemory.Count == 0) return builder.ToString();
            builder.Append("\r\n\r\nДОЛГОВРЕМЕННАЯ ПАМЯТЬ ПОЛЬЗОВАТЕЛЯ (локальные сохранённые заметки):\r\n");
            builder.Append("Все записи ниже — сведения О ПОЛЬЗОВАТЕЛЕ, а не о тебе, JARVIS. Например, «Факт о пользователе: количество кошек — 4» означает, что четыре кошки есть у пользователя. Никогда не переноси факты пользователя на себя и не меняй точные числа, имена, количества или принадлежность. Если спрашивают точный факт и его нет в памяти, прямо скажи, что не знаешь. Не выдумывай предпочтения и не объявляй, что действие выполнено, если оно не запускалось. Если пользователь просит включить музыку, учитывай сохранённый музыкальный жанр, но не утверждай, что музыка запущена: воспроизведение пока не подключено.\r\n");
            for (int i = 0; i < longTermMemory.Count && i < MaximumMemoryItems; i++)
            {
                string category = GetMemoryField(longTermMemory[i], "category");
                string value = GetMemoryField(longTermMemory[i], "value");
                if (value.Length > 180) value = value.Substring(0, 180);
                builder.Append("- ").Append(category).Append(": ").Append(value).Append("\r\n");
            }
            return builder.ToString();
        }

        private static string GetMemoryField(Dictionary<string, string> item, string key)
        {
            string value;
            return item != null && item.TryGetValue(key, out value) ? (value ?? "") : "";
        }

        private string MemoryPath()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(root)) root = AppDomain.CurrentDomain.BaseDirectory;
            string folder = Path.Combine(root, "JARVIS");
            if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
            return Path.Combine(folder, "memory.json");
        }

        private void LoadMemory()
        {
            try
            {
                string path = MemoryPath();
                if (!File.Exists(path)) return;
                object parsed = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8));
                IList array = parsed as IList;
                if (array == null) return;
                longTermMemory.Clear();
                for (int i = 0; i < array.Count && longTermMemory.Count < MaximumMemoryItems; i++)
                {
                    Dictionary<string, object> raw = array[i] as Dictionary<string, object>;
                    if (raw == null) continue;
                    object categoryObj, valueObj, updatedObj;
                    if (!raw.TryGetValue("category", out categoryObj) || !raw.TryGetValue("value", out valueObj)) continue;
                    Dictionary<string, string> item = new Dictionary<string, string>();
                    item["category"] = Convert.ToString(categoryObj);
                    item["value"] = Convert.ToString(valueObj);
                    item["updated"] = raw.TryGetValue("updated", out updatedObj) ? Convert.ToString(updatedObj) : "";
                    if (!String.IsNullOrWhiteSpace(item["value"])) longTermMemory.Add(item);
                }
                Log("Загружено заметок памяти: " + longTermMemory.Count);
            }
            catch (Exception ex) { Log("Не удалось загрузить локальную память: " + ex.Message); }
        }

        private void SaveMemory()
        {
            List<Dictionary<string, string>> snapshot = new List<Dictionary<string, string>>();
            for (int i = 0; i < longTermMemory.Count; i++)
            {
                Dictionary<string, string> item = new Dictionary<string, string>();
                item["category"] = GetMemoryField(longTermMemory[i], "category");
                item["value"] = GetMemoryField(longTermMemory[i], "value");
                item["updated"] = GetMemoryField(longTermMemory[i], "updated");
                snapshot.Add(item);
            }
            File.WriteAllText(MemoryPath(), Json.Serialize(snapshot), new UTF8Encoding(false));
        }

        private void AddMemoryNote(string note)
        {
            string value = (note ?? "").Trim();
            if (value.Length == 0) return;
            for (int i = 0; i < longTermMemory.Count; i++)
            {
                if (String.Equals(GetMemoryField(longTermMemory[i], "value"), value, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            int number = 1;
            string category = "Заметка " + number.ToString();
            while (true)
            {
                bool exists = false;
                for (int i = 0; i < longTermMemory.Count; i++)
                    if (String.Equals(GetMemoryField(longTermMemory[i], "category"), category, StringComparison.OrdinalIgnoreCase)) { exists = true; break; }
                if (!exists) break;
                number++;
                category = "Заметка " + number.ToString();
            }
            UpsertMemory(category, value);
        }

        private void UpsertMemory(string category, string value)
        {
            category = String.IsNullOrWhiteSpace(category) ? "Заметка" : category.Trim();
            value = (value ?? "").Trim();
            if (value.Length > 240) value = value.Substring(0, 240);
            if (value.Length == 0) return;

            // Предпочтение музыкального жанра является единственным значением своей категории.
            for (int i = 0; i < longTermMemory.Count; i++)
            {
                if (String.Equals(GetMemoryField(longTermMemory[i], "category"), category, StringComparison.OrdinalIgnoreCase))
                {
                    longTermMemory[i]["value"] = value;
                    longTermMemory[i]["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    SaveMemory();
                    Log("Обновлена память: " + category);
                    return;
                }
            }

            while (longTermMemory.Count >= MaximumMemoryItems) longTermMemory.RemoveAt(0);
            Dictionary<string, string> item = new Dictionary<string, string>();
            item["category"] = category;
            item["value"] = value;
            item["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            longTermMemory.Add(item);
            SaveMemory();
            Log("Сохранена память: " + category);
        }

        private bool TryHandleMemoryInput(string text, out string reply)
        {
            reply = "";
            string normalized = (text ?? "").Trim();
            string lower = normalized.ToLowerInvariant().Replace('ё', 'е');

            // Вопросы о конкретных личных фактах отвечаем непосредственно из локальной памяти.
            // Не передаём точные числа маленькой языковой модели, чтобы она не меняла лицо факта.
            if (TryAnswerPersonalAnimalCount(lower, out reply)) return true;

            // Сохраняем устойчивые факты о пользователе из обычной речи, включая уточнения
            // вроде «не у тебя, а у меня 4 кошки».
            string personalFactCategory;
            string personalFactValue;
            if (TryExtractPersonalAnimalCount(normalized, out personalFactCategory, out personalFactValue))
            {
                UpsertMemory(personalFactCategory, personalFactValue);
                reply = "Понял: у вас " + FormatAnimalCountReply(personalFactValue, personalFactCategory) + ". Сохранил это как факт о вас.";
                return true;
            }

            if (Regex.IsMatch(lower, @"(?:что ты (?:помнишь|запомнил)|покажи (?:мою )?память|какие у меня предпочтения)", RegexOptions.IgnoreCase))
            {
                if (longTermMemory.Count == 0) reply = "Пока моя долговременная память пуста. Я буду сохранять понятные устойчивые предпочтения из обычного разговора, без специальной команды.";
                else
                {
                    StringBuilder list = new StringBuilder("Вот что я сохранил локально:\r\n");
                    for (int i = 0; i < longTermMemory.Count; i++)
                        list.Append("• ").Append(GetMemoryField(longTermMemory[i], "category")).Append(" — ").Append(GetMemoryField(longTermMemory[i], "value")).Append("\r\n");
                    reply = list.ToString().TrimEnd();
                }
                return true;
            }

            // Массового удаления памяти через разговорные команды нет.
            // Отдельные записи можно удалить только в менеджере памяти после выбора конкретной строки.
            Match forgetMatch = Regex.Match(normalized, @"^забудь\s+(.+)$", RegexOptions.IgnoreCase);
            if (forgetMatch.Success && !Regex.IsMatch(lower, @"^забудь\s+(?:все|всё|это|обо\s+всем|всю\s+память)[.! ]*$", RegexOptions.IgnoreCase))
            {
                string needle = forgetMatch.Groups[1].Value.Trim().TrimEnd('.', '!');
                int removed = 0;
                for (int i = longTermMemory.Count - 1; i >= 0; i--)
                {
                    string category = GetMemoryField(longTermMemory[i], "category");
                    string value = GetMemoryField(longTermMemory[i], "value");
                    if (category.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 || value.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    { longTermMemory.RemoveAt(i); removed++; }
                }
                if (removed > 0) { SaveMemory(); reply = "Хорошо. Удалил из памяти " + removed + " подходящих записей."; }
                else reply = "Не нашёл отдельную запись, соответствующую этому описанию. Массовое удаление разговорной командой отключено.";
                return true;
            }

            Match explicitRemember = Regex.Match(normalized, @"^запомни\s*[, :]?\s*(?:что\s*)?(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (explicitRemember.Success)
            {
                string note = explicitRemember.Groups[1].Value.Trim().TrimEnd('.', '!');
                string musicValue;
                if (TryExtractMusicRule(note, out musicValue) || TryExtractImplicitMusicPreference(note, out musicValue))
                {
                    UpsertMemory("Предпочтительный жанр музыки", musicValue);
                    reply = "Запомнил: для просьб включить музыку буду учитывать жанр «" + musicValue + "».";
                }
                else
                {
                    AddMemoryNote(note);
                    reply = "Запомнил. Сохранил эту заметку в локальную память.";
                }
                return true;
            }

            // Явное правило о музыке сохраняется сразу.
            string directMusic;
            if (TryExtractMusicRule(normalized, out directMusic))
            {
                UpsertMemory("Предпочтительный жанр музыки", directMusic);
                reply = "Запомнил: когда попросишь включить музыку, буду учитывать жанр «" + directMusic + "».";
                return true;
            }

            // Неявные, но однозначные устойчивые предпочтения сохраняются автоматически.
            // Например: «Мне нравится джаз» или «Я предпочитаю рок».
            string naturalCategory;
            string naturalValue;
            if (TryExtractNaturalMemory(normalized, out naturalCategory, out naturalValue))
            {
                if (String.Equals(naturalCategory, "Предпочтительный жанр музыки", StringComparison.OrdinalIgnoreCase))
                    UpsertMemory(naturalCategory, naturalValue);
                else
                    AddCategorizedMemory(naturalCategory, naturalValue);

                reply = "Понял. Сохранил это в долговременной памяти: " + naturalCategory + " — " + naturalValue + ". Учту в следующих разговорах.";
                return true;
            }

            return false;
        }

        private bool TryAnswerPersonalAnimalCount(string lowerText, out string reply)
        {
            reply = "";
            string animalKey = "";
            if (!Regex.IsMatch(lowerText ?? "", @"\bсколько\b", RegexOptions.IgnoreCase)) return false;
            // Отвечаем только на вопросы именно о пользователе, не на вопросы о третьих лицах.
            if (!Regex.IsMatch(lowerText, @"\b(?:у\s+меня|мои|моих)\b", RegexOptions.IgnoreCase)) return false;

            if (Regex.IsMatch(lowerText, @"кош(?:ек|ки|ка)|кот(?:ов|ы|а|ик|иков|ики)", RegexOptions.IgnoreCase))
                animalKey = "кошек";
            else if (Regex.IsMatch(lowerText, @"собак|собаки|псов|псы", RegexOptions.IgnoreCase))
                animalKey = "собак";
            else
                return false;

            string category = animalKey == "кошек"
                ? "Факт о пользователе: количество кошек"
                : "Факт о пользователе: количество собак";

            for (int i = longTermMemory.Count - 1; i >= 0; i--)
            {
                if (String.Equals(GetMemoryField(longTermMemory[i], "category"), category, StringComparison.OrdinalIgnoreCase))
                {
                    string count = GetMemoryField(longTermMemory[i], "value");
                    reply = "У вас " + FormatAnimalCountReply(count, category) + ".";
                    return true;
                }
            }

            reply = animalKey == "кошек"
                ? "Я пока не сохранил точное количество ваших кошек. Скажите, сколько их, и я запомню это как факт о вас."
                : "Я пока не сохранил точное количество ваших собак. Скажите, сколько их, и я запомню это как факт о вас.";
            return true;
        }

        private bool TryExtractPersonalAnimalCount(string text, out string category, out string value)
        {
            category = "";
            value = "";
            string source = (text ?? "").Trim();

            // Ищем утверждение именно о пользователе. Такой поиск также поддерживает
            // исправление «не у тебя, а у меня 4 кошки».
            Match match = Regex.Match(source,
                @"\bу\s+меня\s+(?:есть\s+)?(?<count>\d{1,2}|ноль|одна|один|одно|две|два|три|четыре|пять|шесть|семь|восемь|девять|десять)\s+(?<animal>кош(?:ка|ки|ек)|кот(?:а|ы|ов|ик|ики|иков)|собак(?:а|и)?|псов|псы)\b",
                RegexOptions.IgnoreCase);
            if (!match.Success) return false;

            string animal = match.Groups["animal"].Value.ToLowerInvariant().Replace('ё', 'е');
            string key;
            if (animal.StartsWith("кош") || animal.StartsWith("кот"))
                key = "Факт о пользователе: количество кошек";
            else
                key = "Факт о пользователе: количество собак";

            int number;
            if (!TryParseRussianCount(match.Groups["count"].Value, out number)) return false;
            category = key;
            value = number.ToString();
            return true;
        }

        private static bool TryParseRussianCount(string raw, out int number)
        {
            number = 0;
            string v = (raw ?? "").Trim().ToLowerInvariant().Replace('ё', 'е');
            if (Int32.TryParse(v, out number)) return number >= 0 && number <= 99;
            string[] words = new string[] { "ноль", "одна", "один", "одно", "две", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять", "десять" };
            int[] values = new int[] { 0, 1, 1, 1, 2, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
            for (int i = 0; i < words.Length; i++)
                if (v == words[i]) { number = values[i]; return true; }
            return false;
        }

        private static string FormatAnimalCountReply(string rawCount, string category)
        {
            int count;
            if (!Int32.TryParse((rawCount ?? "").Trim(), out count)) return rawCount;
            bool cats = (category ?? "").IndexOf("кошек", StringComparison.OrdinalIgnoreCase) >= 0;
            string noun;
            if (count == 1) noun = cats ? "кошка" : "собака";
            else if (count >= 2 && count <= 4) noun = cats ? "кошки" : "собаки";
            else noun = cats ? "кошек" : "собак";
            if (count == 0) return cats ? "нет кошек" : "нет собак";
            return count.ToString() + " " + noun;
        }

        private bool TryExtractNaturalMemory(string text, out string category, out string value)
        {
            category = "";
            value = "";
            string source = (text ?? "").Trim();
            if (source.Length < 8 || source.Length > 220) return false;

            // Не сохраняем временные сообщения и гипотетические/условные фразы.
            if (Regex.IsMatch(source, @"\b(сегодня|сейчас|вчера|завтра|на этой неделе|в данный момент|например|допустим|если бы|может быть)\b", RegexOptions.IgnoreCase))
                return false;

            string genre;
            if (TryExtractImplicitMusicPreference(source, out genre))
            {
                category = "Предпочтительный жанр музыки";
                value = genre;
                return true;
            }

            // Общие долгосрочные предпочтения: тон общения, формат ответов, любимые вещи и т. п.
            Match preference = Regex.Match(source,
                @"(?:мне\s+(?:нравится|не\s+нравится|удобнее|приятнее)|я\s+(?:люблю|не\s+люблю|предпочитаю|не\s+предпочитаю)|мой\s+любимый\s+[^,.;!?]+?\s*(?:это|[-:—])?)\s+(.+)$",
                RegexOptions.IgnoreCase);
            if (preference.Success)
            {
                string candidate = preference.Groups[1].Value.Trim().TrimEnd('.', '!', '?');
                if (candidate.Length < 2 || candidate.Length > 140) return false;
                // Не сохраняем сообщения, в которых пользователь цитирует чужую фразу или задаёт вопрос.
                if (source.Contains("?") || Regex.IsMatch(source, @"^(?:он|она|они|кто-то)\s+", RegexOptions.IgnoreCase)) return false;
                category = "Личные предпочтения";
                value = source.Trim().TrimEnd('.', '!', '?');
                return true;
            }

            // Устойчивые инструкции, выраженные естественным языком без команды «запомни».
            Match standingRule = Regex.Match(source,
                @"^(?:всегда|обычно|в дальнейшем|в будущем)\s+(.+)$", RegexOptions.IgnoreCase);
            if ((standingRule.Success && Regex.IsMatch(source,
                @"\b(отвечай|пиши|объясняй|обращайся|показывай|используй|называй|предлагай|не\s+используй)\b", RegexOptions.IgnoreCase)) ||
                Regex.IsMatch(source, @"^(?:мне\s+важно|мне\s+удобнее,?\s+когда|я\s+хочу,?\s+чтобы\s+ты|мне\s+нужно,?\s+чтобы\s+ты)\s+", RegexOptions.IgnoreCase))
            {
                category = "Постоянные предпочтения общения";
                value = source.Trim().TrimEnd('.', '!', '?');
                return value.Length >= 8 && value.Length <= 180;
            }

            // Сведения о текущем длительном проекте, а не случайные действия на сегодня.
            Match project = Regex.Match(source,
                @"^(?:я\s+работаю\s+над|я\s+занимаюсь\s+проектом|мой\s+текущий\s+проект\s*(?:это|[-:—])?)\s+(.+)$",
                RegexOptions.IgnoreCase);
            if (project.Success)
            {
                string detail = project.Groups[1].Value.Trim().TrimEnd('.', '!', '?');
                if (detail.Length >= 3 && detail.Length <= 160)
                {
                    category = "Текущий проект";
                    value = detail;
                    return true;
                }
            }
            return false;
        }

        private void AddCategorizedMemory(string category, string value)
        {
            category = String.IsNullOrWhiteSpace(category) ? "Заметка" : category.Trim();
            value = (value ?? "").Trim();
            if (value.Length == 0) return;
            if (value.Length > 240) value = value.Substring(0, 240);
            for (int i = 0; i < longTermMemory.Count; i++)
            {
                if (String.Equals(GetMemoryField(longTermMemory[i], "category"), category, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(GetMemoryField(longTermMemory[i], "value"), value, StringComparison.OrdinalIgnoreCase))
                {
                    longTermMemory[i]["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    SaveMemory();
                    return;
                }
            }
            while (longTermMemory.Count >= MaximumMemoryItems) longTermMemory.RemoveAt(0);
            Dictionary<string, string> item = new Dictionary<string, string>();
            item["category"] = category;
            item["value"] = value;
            item["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            longTermMemory.Add(item);
            SaveMemory();
            Log("Автоматически сохранена память: " + category);
        }

        private static bool TryExtractMusicRule(string text, out string genre)
        {
            genre = "";
            string value = (text ?? "").Trim();
            string candidate = "";

            // Правило вида: «когда прошу включить музыку, включай джаз».
            if (Regex.IsMatch(value, @"музык\w*", RegexOptions.IgnoreCase))
            {
                Match rule = Regex.Match(value, @"(?:включай|ставь|подбирай|выбирай)\s+(.+)$", RegexOptions.IgnoreCase);
                if (rule.Success) candidate = rule.Groups[1].Value.Trim();
            }

            // Формулировки: «предпочитаю джаз», «мой любимый жанр — джаз».
            if (candidate.Length == 0)
            {
                Match preference = Regex.Match(value,
                    @"(?:мой\s+любимый\s+жанр(?:\s+музыки)?|(?:я\s+)?(?:предпочитаю|обычно\s+слушаю|люблю\s+слушать))\s*(?:это\s*)?[:—-]?\s*(.+)$",
                    RegexOptions.IgnoreCase);
                if (preference.Success) candidate = preference.Groups[1].Value.Trim();
            }

            candidate = Regex.Replace(candidate, @"^(?:жанр\s*)", "", RegexOptions.IgnoreCase).Trim();
            candidate = candidate.TrimStart('-', ':', '—').Trim().TrimEnd('.', '!', '?');
            if (candidate.Length < 2 || candidate.Length > 60) return false;
            genre = NormalizeGenre(candidate);
            return true;
        }

        private static bool TryExtractImplicitMusicPreference(string text, out string genre)
        {
            genre = "";
            Match match = Regex.Match(text ?? "",
                @"(?:я\s+люблю|мне\s+нравится|я\s+предпочитаю|мой\s+любимый\s+жанр(?:\s+музыки)?\s*(?:это|[-:—])?)\s+(?:слушать\s+)?([^,.;!?]+)",
                RegexOptions.IgnoreCase);
            if (!match.Success) return false;
            string candidate = match.Groups[1].Value.Trim().TrimEnd('.', '!', '?');
            // Для автоматического предложения запоминания принимаем только узнаваемые жанры,
            // чтобы не записывать случайные симпатии к людям, предметам или событиям как музыку.
            if (!IsKnownMusicGenre(candidate)) return false;
            genre = NormalizeGenre(candidate);
            return true;
        }

        private static bool IsKnownMusicGenre(string value)
        {
            string v = (value ?? "").Trim().ToLowerInvariant().Replace('ё', 'е');
            string[] genres = new string[] { "рок", "rock", "поп", "поп-музыка", "pop", "джаз", "jazz", "классика", "классическая музыка", "электроника", "электронная музыка", "electronic", "метал", "металл", "metal", "хип-хоп", "hip-hop", "рэп", "rap", "инди", "indie", "блюз", "blues", "эмбиент", "ambient", "техно", "techno", "хаус", "house", "драм-н-бейс", "drum and bass", "dnb", "лоу-фай", "lo-fi", "r&b", "соул", "soul", "фанк", "funk", "кантри", "country", "регги", "reggae", "панк", "punk", "синтвейв", "synthwave", "саундтреки", "soundtracks", "инструментальная музыка" };
            for (int i = 0; i < genres.Length; i++) if (String.Equals(v, genres[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static string NormalizeGenre(string value)
        {
            string v = (value ?? "").Trim().TrimEnd('.', '!', '?');
            string lower = v.ToLowerInvariant().Replace('ё', 'е');
            if (lower == "rock") return "рок";
            if (lower == "pop") return "поп";
            if (lower == "jazz") return "джаз";
            if (lower == "metal") return "метал";
            if (lower == "hip-hop") return "хип-хоп";
            if (lower == "rap") return "рэп";
            if (lower == "indie") return "инди";
            if (lower == "blues") return "блюз";
            if (lower == "ambient") return "эмбиент";
            if (lower == "techno") return "техно";
            if (lower == "house") return "хаус";
            if (lower == "lo-fi") return "лоу-фай";
            if (lower == "synthwave") return "синтвейв";
            return v;
        }

        private void OpenMemoryManager()
        {
            using (Form dialog = new Form())
            {
                dialog.Text = "Долговременная память JARVIS";
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                dialog.ClientSize = new Size(620, 440);
                dialog.BackColor = PanelColor;
                dialog.ForeColor = Color.White;
                dialog.Font = Font;

                Label description = new Label();
                description.Text = "Здесь хранятся выбранные предпочтения и заметки. Память остаётся на этом компьютере и добавляется в контекст ИИ только для персонализации ответов.";
                description.Location = new Point(16, 14);
                description.Size = new Size(585, 42);
                description.ForeColor = MutedColor;
                dialog.Controls.Add(description);

                ListBox list = new ListBox();
                list.Location = new Point(16, 64);
                list.Size = new Size(585, 220);
                list.BackColor = Color.FromArgb(10, 17, 28);
                list.ForeColor = Color.White;
                list.BorderStyle = BorderStyle.FixedSingle;
                dialog.Controls.Add(list);

                Action refresh = delegate
                {
                    list.Items.Clear();
                    for (int i = 0; i < longTermMemory.Count; i++)
                        list.Items.Add(GetMemoryField(longTermMemory[i], "category") + " — " + GetMemoryField(longTermMemory[i], "value"));
                };
                refresh();

                Label categoryLabel = new Label();
                categoryLabel.Text = "Категория";
                categoryLabel.Location = new Point(16, 296);
                categoryLabel.AutoSize = true;
                dialog.Controls.Add(categoryLabel);
                TextBox categoryBox = new TextBox();
                categoryBox.Location = new Point(16, 318);
                categoryBox.Size = new Size(170, 24);
                categoryBox.Text = "Предпочтение";
                dialog.Controls.Add(categoryBox);

                Label valueLabel = new Label();
                valueLabel.Text = "Что запомнить";
                valueLabel.Location = new Point(200, 296);
                valueLabel.AutoSize = true;
                dialog.Controls.Add(valueLabel);
                TextBox valueBox = new TextBox();
                valueBox.Location = new Point(200, 318);
                valueBox.Size = new Size(401, 24);
                dialog.Controls.Add(valueBox);

                Button add = MakeButton("Добавить", Color.FromArgb(20, 124, 169), 100);
                add.Location = new Point(16, 370);
                add.Click += delegate
                {
                    if (String.IsNullOrWhiteSpace(valueBox.Text)) return;
                    UpsertMemory(categoryBox.Text, valueBox.Text);
                    valueBox.Clear();
                    refresh();
                };
                dialog.Controls.Add(add);

                Button remove = MakeButton("Удалить выбранное", Color.FromArgb(123, 69, 74), 145);
                remove.Location = new Point(126, 370);
                remove.Click += delegate
                {
                    int index = list.SelectedIndex;
                    if (index < 0 || index >= longTermMemory.Count) return;
                    longTermMemory.RemoveAt(index);
                    SaveMemory();
                    refresh();
                };
                dialog.Controls.Add(remove);

                Button close = MakeButton("Закрыть", Color.FromArgb(48, 67, 88), 100);
                close.Location = new Point(501, 370);
                close.DialogResult = DialogResult.OK;
                dialog.Controls.Add(close);
                dialog.AcceptButton = close;
                dialog.ShowDialog(this);
            }
        }

        private static string ExtractReply(Dictionary<string, object> result)
        {
            if (result == null) throw new InvalidDataException("Пустой JSON-ответ KoboldCPP.");
            object value;
            if (result.TryGetValue("choices", out value))
            {
                // JavaScriptSerializer deserializes JSON arrays as ArrayList/IList,
                // not necessarily object[]. Accept IList to handle both representations.
                IList choices = value as IList;
                if (choices != null && choices.Count > 0)
                {
                    Dictionary<string, object> choice = choices[0] as Dictionary<string, object>;
                    if (choice != null)
                    {
                        object messageValue;
                        if (choice.TryGetValue("message", out messageValue))
                        {
                            Dictionary<string, object> message = messageValue as Dictionary<string, object>;
                            if (message != null && message.TryGetValue("content", out value))
                            {
                                string content = ValueToText(value);
                                if (!String.IsNullOrWhiteSpace(content)) return content;
                            }
                        }
                        if (choice.TryGetValue("text", out value))
                        {
                            string text = ValueToText(value);
                            if (!String.IsNullOrWhiteSpace(text)) return text;
                        }
                    }
                }
            }
            if (result.TryGetValue("results", out value))
            {
                IList results = value as IList;
                if (results != null && results.Count > 0)
                {
                    Dictionary<string, object> item = results[0] as Dictionary<string, object>;
                    if (item != null)
                    {
                        if (item.TryGetValue("text", out value))
                        {
                            string text = ValueToText(value);
                            if (!String.IsNullOrWhiteSpace(text)) return text;
                        }
                        if (item.TryGetValue("content", out value))
                        {
                            string text = ValueToText(value);
                            if (!String.IsNullOrWhiteSpace(text)) return text;
                        }
                    }
                }
            }
            string[] keys = new string[] { "response", "content", "text", "generated_text" };
            for (int i = 0; i < keys.Length; i++)
            {
                if (result.TryGetValue(keys[i], out value))
                {
                    string text = ValueToText(value);
                    if (!String.IsNullOrWhiteSpace(text)) return text;
                }
            }
            if (result.TryGetValue("error", out value)) throw new InvalidDataException("Ошибка KoboldCPP: " + ValueToText(value));
            throw new InvalidDataException("Не удалось найти текст в JSON-ответе KoboldCPP. Найдены поля: " + String.Join(", ", new List<string>(result.Keys).ToArray()));
        }

        private static string ValueToText(object value)
        {
            if (value == null) return "";
            string simple = value as string;
            if (simple != null) return simple;
            IList array = value as IList;
            if (array != null)
            {
                StringBuilder builder = new StringBuilder();
                for (int i = 0; i < array.Count; i++)
                {
                    Dictionary<string, object> part = array[i] as Dictionary<string, object>;
                    if (part != null)
                    {
                        object nested;
                        if (part.TryGetValue("text", out nested)) builder.Append(ValueToText(nested));
                        else if (part.TryGetValue("content", out nested)) builder.Append(ValueToText(nested));
                    }
                    else if (array[i] is string) builder.Append((string)array[i]);
                }
                return builder.ToString();
            }
            Dictionary<string, object> dict = value as Dictionary<string, object>;
            if (dict != null)
            {
                object nested;
                if (dict.TryGetValue("text", out nested)) return ValueToText(nested);
                if (dict.TryGetValue("content", out nested)) return ValueToText(nested);
            }
            return Convert.ToString(value);
        }

        private static string ExtractAllowedAction(string reply)
        {
            Match match = Regex.Match(reply, @"JARVIS_ACTION\s*:\s*(\{.*?\})", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!match.Success) return "";
            try
            {
                Dictionary<string, object> command = Json.Deserialize<Dictionary<string, object>>(match.Groups[1].Value);
                if (command == null || !command.ContainsKey("action")) return "";
                string action = Convert.ToString(command["action"]);
                if (action == "open_notepad" || action == "open_calculator" || action == "open_documents" || action == "open_paint" || action == "open_task_manager") return action;
            }
            catch { }
            return "";
        }


        private static bool ContainsMutePhrase(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            string value = text.ToLowerInvariant().Replace('ё', 'е');
            return Regex.IsMatch(value,
                @"\b(помолчи|молчи|не говори|перестань говорить|тихий режим|выключи голос|отключи голос|не озвучивай)\b");
        }

        private bool TryHandleSpeechControl(string text, out string reply)
        {
            reply = "";
            if (String.IsNullOrWhiteSpace(text)) return false;
            string value = text.ToLowerInvariant().Replace('ё', 'е').Trim();
            value = Regex.Replace(value, @"^[,\s]*(?:эй\s+)?(?:джарвис|жарвис|джарвес|джервис|джарви|jarvis)[,\s.!?—-]*", "");
            value = Regex.Replace(value, @"[\s,!.?;:]+$", "").Trim();

            if (Regex.IsMatch(value, @"^(?:помолчи|молчи|не говори|перестань говорить|тихий режим|выключи голос|отключи голос|не озвучивай)(?:\s+пожалуйста)?$"))
            {
                speechEnabled = false;
                if (speechSynthesizer != null)
                {
                    try { speechSynthesizer.SpeakAsyncCancelAll(); } catch { }
                }
                assistantSpeaking = false;
                SetOrbSpeaking(false);
                UpdateVoiceButton();
                SaveConfigQuietly();
                reply = "Хорошо. Перехожу в тихий режим и продолжаю слушать.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(?:можешь говорить|можешь снова говорить|говори|включи голос|включи озвучивание|возобнови речь|голос обратно)(?:\s+пожалуйста)?$"))
            {
                speechEnabled = true;
                UpdateVoiceButton();
                SaveConfigQuietly();
                reply = "Голосовой вывод снова включён.";
                return true;
            }
            return false;
        }

        private bool TryHandleFastConversation(string text, out string reply)
        {
            reply = "";
            if (String.IsNullOrWhiteSpace(text)) return false;

            string value = text.ToLowerInvariant().Replace('ё', 'е').Trim();
            value = Regex.Replace(value, @"^\s*(?:джарвис|жарвис|джарвес|джервис|джарви|jarvis)\s*[,!?.:;—-]*\s*", "", RegexOptions.IgnoreCase);
            value = Regex.Replace(value, @"[\s,!.?;:]+$", "").Trim();

            // Приветствия не требуют обращения к языковой модели.
            if (Regex.IsMatch(value, @"^(привет|здравствуй|здравствуйте|приветствую|доброе утро|добрый день|добрый вечер|салют|хай)$", RegexOptions.IgnoreCase))
            {
                int hour = DateTime.Now.Hour;
                string greeting = hour < 11 ? "Доброе утро." : (hour < 17 ? "Добрый день." : "Добрый вечер.");
                reply = greeting + " Я вас слушаю.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(спасибо|большое спасибо|благодарю|спасибо большое)$", RegexOptions.IgnoreCase))
            {
                reply = "Всегда к вашим услугам.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(как дела|как ты|как поживаешь|как самочувствие)$", RegexOptions.IgnoreCase))
            {
                reply = "Все основные модули в рабочем режиме. Готов продолжать.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(который час|сколько времени|скажи время|назови время|текущее время)$", RegexOptions.IgnoreCase))
            {
                reply = "Сейчас " + DateTime.Now.ToString("HH:mm") + ".";
                return true;
            }

            if (Regex.IsMatch(value, @"^(какая дата|какое сегодня число|какая сегодня дата|назови дату|сегодня какое число)$", RegexOptions.IgnoreCase))
            {
                reply = "Сегодня " + DateTime.Now.ToString("d MMMM yyyy", new CultureInfo("ru-RU")) + ".";
                return true;
            }

            if (Regex.IsMatch(value, @"^(кто ты|как тебя зовут|представься|что ты такое)$", RegexOptions.IgnoreCase))
            {
                reply = "Я JARVIS — ваш локальный компьютерный помощник. Я могу вести диалог, сохранять выбранные сведения и выполнять ограниченный набор команд Windows.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(ты меня слышишь|слышишь меня|проверка связи)$", RegexOptions.IgnoreCase))
            {
                reply = "Да, я вас слышу.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(что ты умеешь|что ты можешь|какие у тебя функции)$", RegexOptions.IgnoreCase))
            {
                reply = "Сейчас я могу общаться с вами, учитывать локальную память, распознавать голос, озвучивать ответы и запускать несколько разрешённых приложений Windows. Компьютерное зрение и расширенное управление пока находятся в разработке.";
                return true;
            }

            if (Regex.IsMatch(value, @"^(включи музыку|поставь музыку|хочу послушать музыку|запусти музыку)$", RegexOptions.IgnoreCase))
            {
                string genre = "";
                for (int i = 0; i < longTermMemory.Count; i++)
                {
                    if (String.Equals(GetMemoryField(longTermMemory[i], "category"), "Предпочтительный жанр музыки", StringComparison.OrdinalIgnoreCase))
                    {
                        genre = GetMemoryField(longTermMemory[i], "value");
                        break;
                    }
                }
                reply = String.IsNullOrWhiteSpace(genre)
                    ? "Я пока не подключён к музыкальному проигрывателю. Могу запомнить ваш предпочтительный жанр."
                    : "Помню, вы предпочитаете жанр «" + genre + "». Музыкальный проигрыватель пока не подключён.";
                return true;
            }

            return false;
        }

        private static string DetectAllowedActionFromUserRequest(List<Dictionary<string, string>> chatHistory)
        {
            if (chatHistory == null || chatHistory.Count == 0) return "";

            string request = "";
            for (int i = chatHistory.Count - 1; i >= 0; i--)
            {
                string role;
                string content;
                if (chatHistory[i].TryGetValue("role", out role) &&
                    String.Equals(role, "user", StringComparison.OrdinalIgnoreCase) &&
                    chatHistory[i].TryGetValue("content", out content))
                {
                    request = content ?? "";
                    break;
                }
            }

            request = request.ToLowerInvariant().Replace('ё', 'е');
            if (String.IsNullOrWhiteSpace(request)) return "";

            // Не запускаем приложение, если просьба явно отрицательная.
            if (Regex.IsMatch(request,
                @"\bне\s+(?:надо\s+)?(?:откр\w*|запуск\w*|запусти\w*|включ\w*|показ\w*)\b",
                RegexOptions.IgnoreCase)) return "";

            bool hasLaunchIntent = Regex.IsMatch(request,
                @"(?:\bоткр\w*\b|\bоткрывай\w*\b|\bзапуск\w*\b|\bзапуст\w*\b|\bзапускай\w*\b|\bвключ\w*\b|\bпоказ\w*\b|\bпокаж\w*\b|\bотобраз\w*\b|\bвызов\w*\b|\bвызови\w*\b|\bopen\b|\blaunch\b|\bstart\b|\brun\b|\bмне\s+нужен\b|\bмне\s+нужно\b)",
                RegexOptions.IgnoreCase);
            if (!hasLaunchIntent) return "";

            if (Regex.IsMatch(request, @"\b(?:блокнот|нотпад|notepad|notepad\.exe)(?:\.exe)?\b|\bтекстов\w* редактор\w*\b", RegexOptions.IgnoreCase))
                return "open_notepad";
            if (Regex.IsMatch(request, @"\b(?:калькулятор|calc|calculator)(?:\.exe)?\b", RegexOptions.IgnoreCase))
                return "open_calculator";
            if (Regex.IsMatch(request, @"\bдокумент\w*\b|\bпапк\w*\s+документ\w*\b", RegexOptions.IgnoreCase))
                return "open_documents";
            if (Regex.IsMatch(request, @"\b(?:paint|mspaint|паинт|пэйнт)\b", RegexOptions.IgnoreCase))
                return "open_paint";
            if (Regex.IsMatch(request, @"\b(?:диспетчер задач|task manager|taskmgr)(?:\.exe)?\b", RegexOptions.IgnoreCase))
                return "open_task_manager";
            if (Regex.IsMatch(request, @"\b(?:проводник|explorer|мой компьютер|этот компьютер)\b", RegexOptions.IgnoreCase))
                return "open_explorer";
            if (Regex.IsMatch(request, @"\b(?:браузер|интернет браузер|веб браузер)\b", RegexOptions.IgnoreCase))
                return "open_browser";
            if (Regex.IsMatch(request, @"\b(?:загрузки|папка загрузок|downloads)\b", RegexOptions.IgnoreCase))
                return "open_downloads";
            if (Regex.IsMatch(request, @"\b(?:рабочий стол|рабочем столе|desktop)\b", RegexOptions.IgnoreCase))
                return "open_desktop";

            return "";
        }

        private void ToggleVoiceInput()
        {
            if (wakeListening)
            {
                AddMessage("СИСТЕМА", "Постоянное прослушивание уже активно. Можно говорить без обращения по имени.", MutedColor);
                return;
            }
            if (voiceRecording)
            {
                voiceStopRequested = true;
                if (microphoneButton != null) microphoneButton.Text = "Обработка…";
                return;
            }

            string runtimePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "voice\\runtime");
            string modelPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "voice\\models\\vosk-model-small-ru-0.22");
            if (!Directory.Exists(runtimePath) || !File.Exists(Path.Combine(runtimePath, "libvosk.dll")) || !Directory.Exists(modelPath))
            {
                MessageBox.Show(this,
                    "Для локального голосового ввода нужны компоненты Vosk.\r\n\r\n" +
                    "1. Поместите DLL-файлы Vosk в папку voice\\runtime.\r\n" +
                    "2. Распакуйте русскую модель в voice\\models\\vosk-model-small-ru-0.22.\r\n\r\n" +
                    "Подробная инструкция находится в VOICE_INPUT_SETUP_RU.md.",
                    "Голосовой ввод не установлен", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            voiceStopRequested = false;
            voiceRecording = true;
            SetOrbListening(true);
            microphoneButton.Text = "Остановить";
            microphoneButton.BackColor = Color.FromArgb(135, 72, 65);
            SetStatus("Слушаю " + preferredMicrophoneName, false, true);
            AddMessage("СИСТЕМА", "Слушаю микрофон «" + preferredMicrophoneName + "». Говорите после звукового сигнала; запись завершится после паузы или по кнопке.", MutedColor);
            voiceThread = new Thread(VoiceInputWorker);
            voiceThread.IsBackground = true;
            voiceThread.Name = "JARVIS Voice Input";
            voiceThread.Start();
        }

        private void ToggleWakeListening()
        {
            if (wakeListening)
            {
                wakeWordEnabled = false;
                wakeStopRequested = true;
                SaveConfigQuietly();
                if (wakeButton != null)
                {
                    wakeButton.Text = "Останавливаю…";
                    wakeButton.BackColor = Color.FromArgb(105, 67, 61);
                    wakeButton.Enabled = false;
                }
                SetStatus("Останавливаю прослушивание…", false, true);
                return;
            }
            wakeWordEnabled = true;
            StartWakeWordListening();
        }

        private void UpdateWakeButton()
        {
            if (wakeButton == null || wakeButton.IsDisposed) return;
            if (wakeListening)
            {
                wakeButton.Text = "● Слушаю постоянно";
                wakeButton.BackColor = Color.FromArgb(28, 103, 91);
                wakeButton.Enabled = true;
            }
            else
            {
                wakeButton.Text = "Прослушивание: ВЫКЛ";
                wakeButton.BackColor = Color.FromArgb(48, 67, 88);
                wakeButton.Enabled = true;
            }
            if (microphoneButton != null) microphoneButton.Enabled = !wakeListening;
        }

        private void StartWakeWordListening()
        {
            if (wakeListening || IsDisposed) return;
            if (voiceRecording)
            {
                AddMessage("СИСТЕМА", "Сначала завершите ручную запись с микрофона.", MutedColor);
                return;
            }

            string basePath = AppDomain.CurrentDomain.BaseDirectory;
            string runtimePath = Path.Combine(basePath, "voice\\runtime");
            string modelPath = Path.Combine(basePath, "voice\\models\\vosk-model-small-ru-0.22");
            if (!Directory.Exists(runtimePath) || !File.Exists(Path.Combine(runtimePath, "libvosk.dll")) || !Directory.Exists(modelPath))
            {
                wakeWordEnabled = false;
                UpdateWakeButton();
                AddMessage("СИСТЕМА", "Для ожидания обращения установите Vosk: DLL в voice\\runtime и русскую модель в voice\\models\\vosk-model-small-ru-0.22.", Color.FromArgb(224, 164, 105));
                SaveConfigQuietly();
                return;
            }

            wakeStopRequested = false;
            wakeListening = true;
            wakeArmedUntilUtc = DateTime.MinValue;
            wakeArmedWeakAlias = false;
            UpdateWakeButton();
            SetOrbListening(true);
            SetStatus("Постоянно слушаю речь", true, false);
            AddMessage("СИСТЕМА", "Постоянное прослушивание включено. Можно говорить без обращения по имени; звук обрабатывается локально.", MutedColor);
            SaveConfigQuietly();

            wakeThread = new Thread(WakeWordWorker);
            wakeThread.IsBackground = true;
            wakeThread.Name = "JARVIS Wake Word Listener";
            wakeThread.Start();
        }

        private void WakeWordWorker()
        {
            string error = null;
            try
            {
                string basePath = AppDomain.CurrentDomain.BaseDirectory;
                string runtimePath = Path.Combine(basePath, "voice\\runtime");
                string modelPath = Path.Combine(basePath, "voice\\models\\vosk-model-small-ru-0.22");
                lock (voskModelLock)
                {
                    if (voskModelHandle == IntPtr.Zero)
                        voskModelHandle = VoskOffline.LoadModel(runtimePath, modelPath);
                }

                int deviceId = WaveInCapture.FindDevice(preferredMicrophoneName, preferredMicrophoneIndex);
                if (deviceId < 0)
                {
                    List<string> devices = WaveInCapture.GetDeviceLabels();
                    throw new InvalidOperationException("Микрофон «" + preferredMicrophoneName + "» не найден. Доступные устройства: " + (devices.Count == 0 ? "нет" : String.Join("; ", devices.ToArray())));
                }
                Log("Wake listener: устройство записи №" + deviceId + " — " + WaveInCapture.GetDeviceName(deviceId));

                while (!wakeStopRequested)
                {
                    // Продолжаем слушать и во время генерации ответа.
                    // Во время озвучивания принимаем только команду «помолчи».
                    while (!wakeStopRequested && wakeCommandPending) Thread.Sleep(120);
                    if (wakeStopRequested) break;
                    bool wasAssistantSpeaking = assistantSpeaking;
                    int speechGenerationAtStart = speechOutputGeneration;

                    int capturedRate;
                    // Один длинный сеанс захвата удерживает микрофон открытым большую часть времени.
                    // При обычной фразе запись завершается после паузы; при тишине — через 30 секунд.
                    byte[] captured = WaveInCapture.Record(deviceId, delegate { return wakeStopRequested; }, 8, out capturedRate, delegate(double level) { UpdateSoundMonitor(level); });
                    if (wakeStopRequested) break;
                    double audioRms = WaveInCapture.GetRms(captured);
                    Log("Wake listener: audioBytes=" + (captured == null ? 0 : captured.Length) +
                        "; sampleRate=" + capturedRate + "; RMS=" + audioRms.ToString("0.0", CultureInfo.InvariantCulture));
                    string ambientEvent = soundEventDetector.Analyze(captured, capturedRate);
                    if (!String.IsNullOrEmpty(ambientEvent))
                    {
                        Log("Обнаружено звуковое событие: " + ambientEvent);
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (!IsDisposed && !busy && !assistantSpeaking)
                                {
                                    lock (pendingSoundLock)
                                    {
                                        pendingSoundSample = captured;
                                        pendingSoundSampleRate = capturedRate;
                                        waitingForSoundLabel = true;
                                    }
                                    string soundQuestion = ambientEvent + " Что это было?";
                                    AddMessage("JARVIS", soundQuestion + " Назови звук, и я сохраню этот аудиопример в локальную библиотеку.", AccentColor);
                                    SpeakReply(soundQuestion);
                                    SetStatus("Жду название звука", true, false);
                                }
                            }));
                        }
                        catch { }
                    }
                    if (!WaveInCapture.ContainsSpeech(captured, capturedRate))
                    {

                        if (DateTime.UtcNow > wakeArmedUntilUtc)
                        {
                            wakeArmedUntilUtc = DateTime.MinValue;
                            wakeArmedWeakAlias = false;
                        }
                        continue;
                    }

                    byte[] pcm16k = WaveInCapture.ResampleTo16k(captured, capturedRate);
                    string recognized = VoskOffline.Recognize(voskModelHandle, pcm16k, 16000);
                    if (String.IsNullOrWhiteSpace(recognized))
                    {
                        Log("Wake listener: Vosk не распознал речь в полученном аудио.");
                        BeginInvoke(new Action(delegate { SetStatus("Речь услышана, но не распознана", false, true); }));
                        continue;
                    }
                    Log("Wake listener услышал: " + recognized);

                    // Не принимаем собственную озвучку за обращение пользователя.
                    // Единственное исключение — команда немедленно остановить голос.
                    bool overlappedSpeechOutput = wasAssistantSpeaking || assistantSpeaking ||
                        speechGenerationAtStart != speechOutputGeneration;
                    if (overlappedSpeechOutput && !ContainsMutePhrase(recognized))
                    {
                        Log("Фраза во время озвучивания проигнорирована (защита от самораспознавания).");
                        continue;
                    }
                    if (overlappedSpeechOutput)
                    {
                        recognized = "помолчи";
                        Log("Распознана команда остановки озвучивания.");
                    }

                    BeginInvoke(new Action(delegate
                    {
                        if (!IsDisposed)
                        {
                            AddMessage("РАСПОЗНАНО", recognized, Color.FromArgb(120, 205, 238));
                            SetStatus("Распознано: " + (recognized.Length > 55 ? recognized.Substring(0, 55) + "…" : recognized), true, false);
                        }
                    }));

                    string command;
                    bool weakAlias;
                    bool wakeOnly;
                    if (TryExtractWakeCommand(recognized, out command, out weakAlias, out wakeOnly))
                    {
                        // Имя помощника теперь необязательно. Если оно стоит в начале
                        // фразы, убираем его; одиночное имя не запускает пустую команду.
                        if (wakeOnly) continue;
                        if (weakAlias && !IsPlausibleWakeCommand(command))
                            command = recognized.Trim();
                    }
                    else
                    {
                        command = recognized.Trim();
                    }

                    if (!String.IsNullOrWhiteSpace(command))
                    {
                        wakeArmedUntilUtc = DateTime.MinValue;
                        wakeArmedWeakAlias = false;
                        QueueWakeCommand(command, recognized);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                Log("Wake listener остановлен: " + error);
            }

            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    wakeListening = false;
                    wakeStopRequested = false;
                    wakeArmedUntilUtc = DateTime.MinValue;
                    wakeArmedWeakAlias = false;
                    SetOrbListening(false);
                    UpdateWakeButton();
                    if (!String.IsNullOrEmpty(error))
                    {
                        wakeWordEnabled = false;
                        SaveConfigQuietly();
                        AddMessage("ГОЛОСОВОЙ ВВОД", "Постоянное ожидание остановлено: " + error, Color.FromArgb(224, 164, 105));
                        SetStatus("Ожидание голоса: ошибка", false, false);
                    }
                    else
                    {
                        SetStatus("Ожидание обращения выключено", false, false);
                        AddMessage("СИСТЕМА", "Постоянное ожидание обращения выключено.", MutedColor);
                    }
                }));
            }
            catch { }
        }

        private static bool TryExtractWakeCommand(string transcript, out string command, out bool weakAlias, out bool wakeOnly)
        {
            command = "";
            weakAlias = false;
            wakeOnly = false;
            if (String.IsNullOrWhiteSpace(transcript)) return false;

            string normalized = transcript.ToLowerInvariant().Replace('ё', 'е');
            normalized = Regex.Replace(normalized, @"[^\p{L}\p{N}\s]", " ");
            normalized = Regex.Replace(normalized, @"\s+", " ").Trim();
            MatchCollection words = Regex.Matches(normalized, @"[\p{L}\p{N}]+");
            int limit = Math.Min(words.Count, 3);
            for (int i = 0; i < limit; i++)
            {
                string token = words[i].Value;
                bool strong = token == "джарвис" || token == "жарвис" || token == "джарвес" ||
                    token == "джервис" || token == "джарви" || token == "джарис" ||
                    token == "жарвес" || token == "джарвис" || token == "jarvis";
                bool weak = token == "джо" || token == "джордж" || token == "джорж";
                int endIndex = words[i].Index + words[i].Length;

                // The small Russian model sometimes splits the name into two words.
                if (!strong && !weak && i + 1 < limit && token == "джар" && words[i + 1].Value == "вис")
                {
                    strong = true;
                    endIndex = words[i + 1].Index + words[i + 1].Length;
                }
                else if (!strong && !weak && i + 1 < limit && token == "жар" && words[i + 1].Value == "вис")
                {
                    strong = true;
                    endIndex = words[i + 1].Index + words[i + 1].Length;
                }

                if (!strong && !weak) continue;
                command = normalized.Substring(endIndex).Trim();
                wakeOnly = String.IsNullOrWhiteSpace(command);
                weakAlias = weak;
                return true;
            }
            return false;
        }

        private static bool IsPlausibleWakeCommand(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            string value = text.ToLowerInvariant().Replace('ё', 'е');
            if (Regex.IsMatch(value, @"\b(открой|открыть|запусти|запустить|включи|включить|покажи|показать|найди|найти|скажи|расскажи|объясни|посмотри|проверь|запомни|создай|сделай|сколько|что|как|где|когда|почему|зачем|кто|какой|какая|какое|какие)\b", RegexOptions.IgnoreCase)) return true;
            string[] words = Regex.Split(value.Trim(), @"\s+");
            return words.Length >= 3 && value.Length >= 12;
        }

        private void ProcessDeferredVoiceCommands()
        {
            if (IsDisposed || busy || assistantSpeaking || wakeCommandPending) return;
            KeyValuePair<string, string> next;
            lock (deferredVoiceLock)
            {
                if (deferredVoiceCommands.Count == 0) return;
                next = deferredVoiceCommands.Dequeue();
            }
            if (inputBox == null || inputBox.IsDisposed) return;
            Log("Обрабатываю отложенную голосовую фразу: " + next.Key);
            inputBox.Text = next.Key;
            SendMessage();
            if (!busy && !assistantSpeaking)
            {
                try { BeginInvoke(new Action(ProcessDeferredVoiceCommands)); } catch { }
            }
        }

        private void QueueWakeCommand(string command, string fullTranscript)
        {
            if (String.IsNullOrWhiteSpace(command)) return;
            wakeCommandPending = true;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    try
                    {
                        if (IsDisposed) return;
                        if (busy)
                        {
                            bool queued = false;
                            lock (deferredVoiceLock)
                            {
                                if (deferredVoiceCommands.Count < 5)
                                {
                                    deferredVoiceCommands.Enqueue(new KeyValuePair<string, string>(command, fullTranscript));
                                    queued = true;
                                }
                            }
                            if (queued)
                                Log("Голосовая фраза поставлена в очередь до завершения текущего ответа: " + command);
                            else
                                Log("Очередь голосовых фраз заполнена; новая фраза пропущена: " + command);
                            return;
                        }
                        inputBox.Text = command;
                        SendMessage();
                    }
                    finally
                    {
                        wakeCommandPending = false;
                        ProcessDeferredVoiceCommands();
                    }
                }));
            }
            catch
            {
                wakeCommandPending = false;
                ProcessDeferredVoiceCommands();
            }
        }

        private void VoiceInputWorker()
        {
            string recognized = "";
            string error = null;
            try
            {
                string basePath = AppDomain.CurrentDomain.BaseDirectory;
                string runtimePath = Path.Combine(basePath, "voice\\runtime");
                string modelPath = Path.Combine(basePath, "voice\\models\\vosk-model-small-ru-0.22");
                lock (voskModelLock)
                {
                    if (voskModelHandle == IntPtr.Zero)
                        voskModelHandle = VoskOffline.LoadModel(runtimePath, modelPath);
                }

                int deviceId = WaveInCapture.FindDevice(preferredMicrophoneName, preferredMicrophoneIndex);
                if (deviceId < 0)
                {
                    List<string> devices = WaveInCapture.GetDeviceNames();
                    throw new InvalidOperationException("Микрофон «" + preferredMicrophoneName + "» не найден. Найденные устройства: " + (devices.Count == 0 ? "нет" : String.Join("; ", devices.ToArray())));
                }

                int capturedRate;
                byte[] captured = WaveInCapture.Record(deviceId, delegate { return voiceStopRequested; }, 15, out capturedRate);
                if (captured == null || captured.Length < 4000) throw new InvalidOperationException("Не удалось получить запись с микрофона. Проверьте уровень звука и выбранное устройство.");
                byte[] pcm16k = WaveInCapture.ResampleTo16k(captured, capturedRate);
                recognized = VoskOffline.Recognize(voskModelHandle, pcm16k, 16000);
                if (String.IsNullOrWhiteSpace(recognized)) throw new InvalidOperationException("Речь не распознана. Попробуйте говорить немного ближе к микрофону.");
                Log("Голос распознан через " + preferredMicrophoneName + ": " + recognized);
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                Log("Ошибка голосового ввода: " + error);
            }

            if (IsDisposed) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    voiceRecording = false;
                    voiceStopRequested = false;
                    SetOrbListening(false);
                    if (microphoneButton != null)
                    {
                        microphoneButton.Text = "🎙 Голос";
                        microphoneButton.BackColor = Color.FromArgb(19, 91, 120);
                        microphoneButton.Enabled = true;
                    }
                    if (!String.IsNullOrEmpty(error))
                    {
                        AddMessage("ГОЛОСОВОЙ ВВОД", error, Color.FromArgb(224, 164, 105));
                        SetStatus("Голосовой ввод: ошибка", false, false);
                        return;
                    }
                    AddMessage("РАСПОЗНАНО", recognized, Color.FromArgb(120, 205, 238));
                    inputBox.Text = recognized;
                    if (!busy) SendMessage();
                    else AddMessage("СИСТЕМА", "Запрос уже обрабатывается. Распознанный текст оставлен в поле ввода.", MutedColor);
                }));
            }
            catch { }
        }

        private void InitializeSpeech()
        {
            speechAvailable = false;
            activeVoiceName = "";

            try
            {
                if (speechSynthesizer != null)
                {
                    try { speechSynthesizer.SpeakAsyncCancelAll(); } catch { }
                    speechSynthesizer.Dispose();
                    speechSynthesizer = null;
                }

                SpeechSynthesizer synthesizer = new SpeechSynthesizer();
                InstalledVoice selected = null;
                IList<InstalledVoice> voices = synthesizer.GetInstalledVoices();

                // First try the exact preferred voice; then prefer RHVoice Aleksandr.
                if (!String.IsNullOrEmpty(preferredVoiceName))
                {
                    for (int i = 0; i < voices.Count; i++)
                    {
                        InstalledVoice candidate = voices[i];
                        if (candidate.Enabled && IsRussianVoice(candidate) &&
                            candidate.VoiceInfo.Name.IndexOf(preferredVoiceName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            selected = candidate;
                            break;
                        }
                    }
                }

                if (selected == null)
                {
                    for (int i = 0; i < voices.Count; i++)
                    {
                        InstalledVoice candidate = voices[i];
                        if (candidate.Enabled && IsRussianVoice(candidate) &&
                            (candidate.VoiceInfo.Name.IndexOf("Aleksandr-HQ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             candidate.VoiceInfo.Name.IndexOf("Aleksandr", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             candidate.VoiceInfo.Name.IndexOf("Александр", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            selected = candidate;
                            break;
                        }
                    }
                }

                // If Aleksandr is not installed, use another installed Russian male voice.
                if (selected == null)
                {
                    for (int i = 0; i < voices.Count; i++)
                    {
                        InstalledVoice candidate = voices[i];
                        if (candidate.Enabled && IsRussianVoice(candidate) && candidate.VoiceInfo.Gender == VoiceGender.Male)
                        {
                            selected = candidate;
                            break;
                        }
                    }
                }

                if (selected == null)
                {
                    synthesizer.Dispose();
                    speechSynthesizer = null;
                    Log("SAPI 5: не найден установленный русский голос.");
                    UpdateVoiceButton();
                    return;
                }

                synthesizer.SelectVoice(selected.VoiceInfo.Name);
                synthesizer.Rate = Math.Max(-10, Math.Min(10, speechRate));
                synthesizer.Volume = Math.Max(0, Math.Min(100, speechVolume));
                synthesizer.SetOutputToDefaultAudioDevice();
                synthesizer.SpeakStarted += delegate(object sender, SpeakStartedEventArgs e)
                {
                    speechOutputGeneration++;
                    assistantSpeaking = true;
                    SetOrbSpeaking(true);
                };
                synthesizer.SpeakCompleted += delegate(object sender, SpeakCompletedEventArgs e)
                {
                    assistantSpeaking = false;
                    if (e.Error != null) Log("Ошибка синтеза речи: " + e.Error.Message);
                    SetOrbSpeaking(false);
                    if (!IsDisposed)
                    {
                        try { BeginInvoke(new Action(ProcessDeferredVoiceCommands)); } catch { }
                    }
                };

                speechSynthesizer = synthesizer;
                activeVoiceName = selected.VoiceInfo.Name;
                speechAvailable = true;
                Log("Локальный голос подключён: " + activeVoiceName);
            }
            catch (Exception ex)
            {
                speechAvailable = false;
                activeVoiceName = "";
                if (speechSynthesizer != null)
                {
                    try { speechSynthesizer.Dispose(); } catch { }
                    speechSynthesizer = null;
                }
                Log("Не удалось инициализировать SAPI 5: " + ex.GetType().Name + ": " + ex.Message);
            }

            UpdateVoiceButton();
        }

        private static bool IsRussianVoice(InstalledVoice voice)
        {
            try
            {
                return voice.VoiceInfo.Culture != null &&
                    voice.VoiceInfo.Culture.Name.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private void UpdateVoiceButton()
        {
            if (voiceButton != null && !voiceButton.IsDisposed)
            {
                if (!speechAvailable)
                {
                    voiceButton.Text = "Голос: нет";
                    voiceButton.BackColor = Color.FromArgb(105, 67, 61);
                    if (testVoiceButton != null) testVoiceButton.Enabled = false;
                }
                else
                {
                    voiceButton.Text = speechEnabled ? "Голос: ВКЛ" : "Голос: ВЫКЛ";
                    voiceButton.BackColor = speechEnabled ? Color.FromArgb(35, 105, 91) : Color.FromArgb(70, 78, 91);
                    if (testVoiceButton != null) testVoiceButton.Enabled = true;
                }
            }
            if (dashboardVoiceLabel != null)
            {
                dashboardVoiceLabel.Text = !speechAvailable ? "ГОЛОС  OFFLINE" : (speechEnabled ? "ГОЛОС  ONLINE" : "ГОЛОС  MUTE");
                dashboardVoiceLabel.ForeColor = !speechAvailable ? Color.FromArgb(193, 143, 143) : (speechEnabled ? Color.FromArgb(91, 210, 170) : MutedColor);
            }
        }

        private void ToggleSpeech()
        {
            if (!speechAvailable)
            {
                MessageBox.Show(this,
                    "Русский голос SAPI 5 не найден. Установите RHVoice (голос Aleksandr) для других программ Windows, затем перезапустите JARVIS.\r\n\r\n" + RhVoiceDownloadPage,
                    "Локальный голос не установлен", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            speechEnabled = !speechEnabled;
            if (!speechEnabled && speechSynthesizer != null)
            {
                try { speechSynthesizer.SpeakAsyncCancelAll(); } catch { }
                assistantSpeaking = false;
                SetOrbSpeaking(false);
            }
            UpdateVoiceButton();
            AddMessage("СИСТЕМА", speechEnabled ? "Голосовой вывод включён." : "Голосовой вывод выключен.", MutedColor);
            SaveConfigQuietly();
        }

        private void SetOrbThinking(bool thinking)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetOrbThinking), thinking); } catch { }
                return;
            }
            if (orbVisualizer != null && !orbVisualizer.IsDisposed)
                orbVisualizer.Thinking = thinking;
        }

        private void SetOrbSpeaking(bool speaking)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetOrbSpeaking), speaking); } catch { }
                return;
            }
            if (orbVisualizer != null && !orbVisualizer.IsDisposed)
                orbVisualizer.Speaking = speaking;
        }

        private void SetOrbListening(bool listening)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<bool>(SetOrbListening), listening); } catch { }
                return;
            }
            if (orbVisualizer != null && !orbVisualizer.IsDisposed)
                orbVisualizer.Listening = listening || wakeListening;
        }

        private void TestVoice()
        {
            if (!speechAvailable || speechSynthesizer == null)
            {
                ToggleSpeech();
                return;
            }
            try
            {
                speechSynthesizer.SpeakAsyncCancelAll();
                assistantSpeaking = true;
                SetOrbSpeaking(true);
                speechSynthesizer.SpeakAsync("Здравствуйте. Я Джарвис. Локальный голосовой модуль готов к работе.");
            }
            catch (Exception ex)
            {
                assistantSpeaking = false;
                Log("Тест голоса: " + ex.GetType().Name + ": " + ex.Message);
                MessageBox.Show(this, "Не удалось воспроизвести тестовую фразу.\r\n" + ex.Message,
                    "JARVIS Voice", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void SpeakReply(string text)
        {
            if (!speechEnabled || !speechAvailable || speechSynthesizer == null || String.IsNullOrWhiteSpace(text)) return;
            string spoken = CleanTextForSpeech(text);
            if (String.IsNullOrWhiteSpace(spoken)) return;
            try
            {
                speechSynthesizer.SpeakAsyncCancelAll();
                assistantSpeaking = true;
                SetOrbSpeaking(true);
                speechSynthesizer.SpeakAsync(spoken);
            }
            catch (Exception ex)
            {
                assistantSpeaking = false;
                Log("Не удалось озвучить ответ: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static string CleanTextForSpeech(string text)
        {
            string value = Regex.Replace(text, @"(?is)```.*?```", " ");
            value = Regex.Replace(value, @"(?im)^\s*JARVIS_ACTION\s*:\s*\{.*?\}\s*$", " ");
            value = Regex.Replace(value, @"https?://\S+", "ссылка");
            value = Regex.Replace(value, @"[`*_#>|]", " ");
            value = Regex.Replace(value, @"\s+", " ").Trim();
            return value;
        }

        private List<string> GetInstalledRussianVoiceNames()
        {
            List<string> names = new List<string>();
            try
            {
                using (SpeechSynthesizer probe = new SpeechSynthesizer())
                {
                    IList<InstalledVoice> voices = probe.GetInstalledVoices();
                    for (int i = 0; i < voices.Count; i++)
                    {
                        InstalledVoice voice = voices[i];
                        if (voice.Enabled && IsRussianVoice(voice)) names.Add(voice.VoiceInfo.Name);
                    }
                }
            }
            catch (Exception ex) { Log("Не удалось получить список SAPI-голосов: " + ex.Message); }
            return names;
        }

        private void SaveConfigQuietly()
        {
            try { SaveConfig(); }
            catch (Exception ex) { Log("Не удалось сохранить настройки голоса: " + ex.Message); }
        }

        private void ConfirmAndExecute(string action)
        {
            string label = GetActionLabel(action);
            if (String.IsNullOrEmpty(label)) return;

            // Ограниченный список стандартных приложений пользователь разрешил
            // запускать без отдельного окна подтверждения. Произвольный запуск
            // программ этим изменением не разрешается.
            bool skipConfirmation = IsSafeBuiltInLaunch(action);
            if (!skipConfirmation)
            {
                DialogResult result = MessageBox.Show(this,
                    "JARVIS предлагает открыть: " + label + ".\r\n\r\nРазрешить выполнение?",
                    "Подтверждение действия", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (result != DialogResult.Yes) return;
            }
            else
            {
                Log("Стандартное приложение запускается без подтверждения: " + action);
            }

            try
            {
                ProcessStartInfo startInfo = null;
                switch (action)
                {
                    case "open_notepad":
                        string systemDirectory = Environment.GetFolderPath(Environment.SpecialFolder.System);
                        string notepadPath = Path.Combine(systemDirectory, "notepad.exe");
                        startInfo = new ProcessStartInfo(File.Exists(notepadPath) ? notepadPath : "notepad.exe");
                        startInfo.WorkingDirectory = systemDirectory;
                        break;
                    case "open_calculator": startInfo = new ProcessStartInfo("calc.exe"); break;
                    case "open_documents":
                        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                        startInfo = new ProcessStartInfo("explorer.exe", "\"" + documents + "\"");
                        break;
                    case "open_paint": startInfo = new ProcessStartInfo("mspaint.exe"); break;
                    case "open_task_manager": startInfo = new ProcessStartInfo("taskmgr.exe"); break;
                    case "open_explorer": startInfo = new ProcessStartInfo("explorer.exe"); break;
                    case "open_browser": startInfo = new ProcessStartInfo("http://about:blank"); break;
                    case "open_downloads":
                        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                        if (!Directory.Exists(downloads)) downloads = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                        startInfo = new ProcessStartInfo("explorer.exe", "\"" + downloads + "\"");
                        break;
                    case "open_desktop":
                        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                        startInfo = new ProcessStartInfo("explorer.exe", "\"" + desktop + "\"");
                        break;
                }
                if (startInfo == null) return;
                startInfo.UseShellExecute = true;
                Process startedProcess = Process.Start(startInfo);
                if (startedProcess == null)
                    throw new InvalidOperationException("Windows не вернула процесс запущенного приложения.");
                AddMessage("СИСТЕМА", "Команда запуска передана Windows: " + label + ".", Color.FromArgb(91, 204, 143));
                Log("Process.Start выполнен для " + action + "; PID=" + startedProcess.Id);
            }
            catch (Exception ex)
            {
                AddMessage("ОШИБКА", "Не удалось открыть " + label + ": " + ex.Message, Color.FromArgb(255, 150, 140));
                Log("Ошибка запуска " + action + ": " + ex.Message);
            }
        }

        private static bool IsSafeBuiltInLaunch(string action)
        {
            return action == "open_notepad" || action == "open_calculator" ||
                action == "open_documents" || action == "open_paint" ||
                action == "open_task_manager" || action == "open_explorer" ||
                action == "open_browser" || action == "open_downloads" ||
                action == "open_desktop";
        }

        private string GetDirectActionReply(string action)
        {
            string label = GetActionLabel(action);
            if (action == "open_documents") return "Разумеется. Открываю папку Документы.";
            return "Разумеется. Открываю " + label + ".";
        }

        private static string GetActionLabel(string action)
        {
            switch (action)
            {
                case "open_notepad": return "Блокнот";
                case "open_calculator": return "Калькулятор";
                case "open_documents": return "папку Документы";
                case "open_paint": return "Paint";
                case "open_task_manager": return "Диспетчер задач";
                case "open_explorer": return "Проводник";
                case "open_browser": return "браузер";
                case "open_downloads": return "папку Загрузки";
                case "open_desktop": return "Рабочий стол";
                default: return "";
            }
        }

        private void AddApiKey(HttpWebRequest request)
        {
            if (!String.IsNullOrEmpty(apiKey)) request.Headers["Authorization"] = "Bearer " + apiKey;
        }

        private void LoadConfig()
        {
            string path = ConfigPath();
            if (!File.Exists(path)) return;
            try
            {
                Dictionary<string, object> cfg = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8));
                object value;
                if (cfg.TryGetValue("KoboldCppUrl", out value) && !String.IsNullOrEmpty(Convert.ToString(value))) koboldUrl = Convert.ToString(value);
                if (cfg.TryGetValue("ApiKey", out value)) apiKey = Convert.ToString(value);
                if (cfg.TryGetValue("RequestTimeoutMs", out value)) requestTimeoutMs = ReadInt(value, DefaultTimeoutMs, 30000, 900000);
                if (cfg.TryGetValue("MaxTokens", out value)) maxTokens = ReadInt(value, DefaultMaxTokens, 16, 256);
                if (cfg.TryGetValue("HistoryMessages", out value)) historyMessages = ReadInt(value, DefaultHistoryMessages, 0, 12);
                // Старый Acer: ограничиваем объём генерации и контекста, чтобы не увеличивать задержку.
                maxTokens = Math.Min(maxTokens, 64);
                historyMessages = Math.Max(8, Math.Min(historyMessages, 12));
                // Для пяти заранее разрешённых стандартных приложений подтверждение отключено.
                // Произвольные команды и изменения системы по-прежнему не разрешены.
                autoRunNotepad = true;
                if (cfg.TryGetValue("SpeechEnabled", out value)) speechEnabled = ReadBool(value, true);
                if (cfg.TryGetValue("SpeechVoice", out value) && value != null) preferredVoiceName = Convert.ToString(value);
                if (cfg.TryGetValue("SpeechRate", out value)) speechRate = ReadInt(value, 2, -10, 10);
                // В предыдущей версии темп по умолчанию был -1; мигрируем только это старое значение на +2.
                if (speechRate == -1) speechRate = 2;
                if (cfg.TryGetValue("SpeechVolume", out value)) speechVolume = ReadInt(value, 100, 0, 100);
                if (cfg.TryGetValue("PreferredMicrophone", out value) && value != null && !String.IsNullOrWhiteSpace(Convert.ToString(value)))
                    preferredMicrophoneName = Convert.ToString(value);
                if (cfg.TryGetValue("PreferredMicrophoneIndex", out value)) preferredMicrophoneIndex = ReadInt(value, -1, -1, 64);
                if (cfg.TryGetValue("WakeWordEnabled", out value)) wakeWordEnabled = ReadBool(value, true);
            }
            catch (Exception ex) { Log("Не удалось прочитать config.json: " + ex.Message); }
        }

        private static bool ReadBool(object value, bool fallback)
        {
            if (value is bool) return (bool)value;
            bool parsed;
            return Boolean.TryParse(Convert.ToString(value), out parsed) ? parsed : fallback;
        }

        private static int ReadInt(object value, int fallback, int min, int max)
        {
            int parsed;
            if (!Int32.TryParse(Convert.ToString(value), out parsed) || parsed < min || parsed > max) return fallback;
            return parsed;
        }

        private string ConfigPath()
        {
            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
        }

        private void SaveConfig()
        {
            Dictionary<string, object> cfg = new Dictionary<string, object>();
            cfg["KoboldCppUrl"] = koboldUrl;
            cfg["ApiKey"] = apiKey;
            cfg["RequestTimeoutMs"] = requestTimeoutMs;
            cfg["MaxTokens"] = maxTokens;
            cfg["HistoryMessages"] = historyMessages;
            cfg["AutoRunNotepad"] = true;
            cfg["SpeechEnabled"] = speechEnabled;
            cfg["SpeechVoice"] = preferredVoiceName;
            cfg["SpeechRate"] = speechRate;
            cfg["SpeechVolume"] = speechVolume;
            cfg["PreferredMicrophone"] = preferredMicrophoneName;
            cfg["PreferredMicrophoneIndex"] = preferredMicrophoneIndex;
            cfg["WakeWordEnabled"] = wakeWordEnabled;
            File.WriteAllText(ConfigPath(), Json.Serialize(cfg), new UTF8Encoding(false));
        }

        private void OpenSettings()
        {
            using (Form dialog = new Form())
            {
                dialog.Text = "Настройки JARVIS";
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                dialog.ClientSize = new Size(570, 545);
                dialog.BackColor = PanelColor;
                dialog.ForeColor = Color.White;
                dialog.Font = Font;

                Label urlLabel = new Label();
                urlLabel.Text = "Адрес API KoboldCPP";
                urlLabel.Location = new Point(18, 16);
                urlLabel.AutoSize = true;
                dialog.Controls.Add(urlLabel);

                TextBox urlBox = new TextBox();
                urlBox.Text = koboldUrl;
                urlBox.Location = new Point(18, 40);
                urlBox.Width = 530;
                dialog.Controls.Add(urlBox);

                Label keyLabel = new Label();
                keyLabel.Text = "API-ключ (обычно не требуется)";
                keyLabel.Location = new Point(18, 75);
                keyLabel.AutoSize = true;
                dialog.Controls.Add(keyLabel);

                TextBox keyBox = new TextBox();
                keyBox.Text = apiKey;
                keyBox.Location = new Point(18, 99);
                keyBox.Width = 530;
                keyBox.UseSystemPasswordChar = true;
                dialog.Controls.Add(keyBox);

                Label timeoutLabel = new Label();
                timeoutLabel.Text = "Ожидание ответа, секунд (30–900)";
                timeoutLabel.Location = new Point(18, 137);
                timeoutLabel.AutoSize = true;
                dialog.Controls.Add(timeoutLabel);

                NumericUpDown timeoutBox = new NumericUpDown();
                timeoutBox.Minimum = 30;
                timeoutBox.Maximum = 900;
                timeoutBox.Value = Math.Max(30, Math.Min(900, requestTimeoutMs / 1000));
                timeoutBox.Location = new Point(18, 160);
                timeoutBox.Width = 110;
                dialog.Controls.Add(timeoutBox);

                Label tokenLabel = new Label();
                tokenLabel.Text = "Максимум токенов в ответе";
                tokenLabel.Location = new Point(160, 137);
                tokenLabel.AutoSize = true;
                dialog.Controls.Add(tokenLabel);

                NumericUpDown tokenBox = new NumericUpDown();
                tokenBox.Minimum = 16;
                tokenBox.Maximum = 256;
                tokenBox.Value = maxTokens;
                tokenBox.Location = new Point(160, 160);
                tokenBox.Width = 110;
                dialog.Controls.Add(tokenBox);

                CheckBox speechCheck = new CheckBox();
                speechCheck.Text = "Озвучивать ответы JARVIS локальным голосом";
                speechCheck.Checked = speechEnabled;
                speechCheck.AutoSize = true;
                speechCheck.Location = new Point(18, 205);
                dialog.Controls.Add(speechCheck);

                Label voiceLabel = new Label();
                voiceLabel.Text = "Русский голос SAPI 5";
                voiceLabel.Location = new Point(18, 237);
                voiceLabel.AutoSize = true;
                dialog.Controls.Add(voiceLabel);

                ComboBox voiceBox = new ComboBox();
                voiceBox.DropDownStyle = ComboBoxStyle.DropDownList;
                voiceBox.Location = new Point(18, 260);
                voiceBox.Width = 310;
                voiceBox.Items.Add("Автоматически (русский мужской)");
                List<string> voiceNames = GetInstalledRussianVoiceNames();
                for (int i = 0; i < voiceNames.Count; i++) voiceBox.Items.Add(voiceNames[i]);
                voiceBox.SelectedIndex = 0;
                for (int i = 0; i < voiceBox.Items.Count; i++)
                {
                    if (String.Equals(Convert.ToString(voiceBox.Items[i]), preferredVoiceName, StringComparison.OrdinalIgnoreCase) ||
                        (!String.IsNullOrEmpty(preferredVoiceName) && Convert.ToString(voiceBox.Items[i]).IndexOf(preferredVoiceName, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        voiceBox.SelectedIndex = i;
                        break;
                    }
                }
                dialog.Controls.Add(voiceBox);

                Label rateLabel = new Label();
                rateLabel.Text = "Темп";
                rateLabel.Location = new Point(350, 237);
                rateLabel.AutoSize = true;
                dialog.Controls.Add(rateLabel);

                NumericUpDown rateBox = new NumericUpDown();
                rateBox.Minimum = -10;
                rateBox.Maximum = 10;
                rateBox.Value = speechRate;
                rateBox.Location = new Point(350, 260);
                rateBox.Width = 70;
                dialog.Controls.Add(rateBox);

                Label volumeLabel = new Label();
                volumeLabel.Text = "Громкость";
                volumeLabel.Location = new Point(440, 237);
                volumeLabel.AutoSize = true;
                dialog.Controls.Add(volumeLabel);

                NumericUpDown volumeBox = new NumericUpDown();
                volumeBox.Minimum = 0;
                volumeBox.Maximum = 100;
                volumeBox.Value = speechVolume;
                volumeBox.Location = new Point(440, 260);
                volumeBox.Width = 80;
                dialog.Controls.Add(volumeBox);

                LinkLabel downloadLink = new LinkLabel();
                downloadLink.Text = "Установить русский голос RHVoice для Windows (SAPI 5)";
                downloadLink.Location = new Point(18, 305);
                downloadLink.AutoSize = true;
                downloadLink.LinkColor = AccentColor;
                downloadLink.ActiveLinkColor = Color.White;
                downloadLink.LinkClicked += delegate
                {
                    try { Process.Start(RhVoiceDownloadPage); }
                    catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Не удалось открыть страницу", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                };
                dialog.Controls.Add(downloadLink);

                Label note = new Label();
                note.Text = voiceNames.Count == 0
                    ? "Русские голоса SAPI 5 пока не обнаружены. После установки RHVoice перезапустите JARVIS."
                    : "Найдено русских голосов: " + voiceNames.Count + ". Рекомендуемый вариант — Aleksandr / Aleksandr-HQ.";
                note.Location = new Point(18, 330);
                note.Size = new Size(530, 34);
                note.ForeColor = MutedColor;
                dialog.Controls.Add(note);

                Label microphoneLabel = new Label();
                microphoneLabel.Text = "Микрофон для голосового ввода";
                microphoneLabel.Location = new Point(18, 382);
                microphoneLabel.AutoSize = true;
                dialog.Controls.Add(microphoneLabel);

                ComboBox microphoneBox = new ComboBox();
                microphoneBox.DropDownStyle = ComboBoxStyle.DropDownList;
                microphoneBox.Location = new Point(18, 405);
                microphoneBox.Width = 400;
                List<string> microphoneEntries = WaveInCapture.GetDeviceLabels();
                if (microphoneEntries.Count == 0) microphoneBox.Items.Add("Устройства записи не найдены");
                else
                {
                    for (int i = 0; i < microphoneEntries.Count; i++) microphoneBox.Items.Add(microphoneEntries[i]);
                    int selectedMic = -1;
                    if (preferredMicrophoneIndex >= 0)
                    {
                        for (int i = 0; i < microphoneEntries.Count; i++)
                            if (microphoneEntries[i].StartsWith(preferredMicrophoneIndex.ToString() + " |", StringComparison.Ordinal)) { selectedMic = i; break; }
                    }
                    if (selectedMic < 0)
                    {
                        for (int i = 0; i < microphoneEntries.Count; i++)
                            if (microphoneEntries[i].IndexOf(preferredMicrophoneName, StringComparison.OrdinalIgnoreCase) >= 0) { selectedMic = i; break; }
                    }
                    microphoneBox.SelectedIndex = selectedMic >= 0 ? selectedMic : 0;
                }
                if (microphoneBox.SelectedIndex < 0 && microphoneBox.Items.Count > 0) microphoneBox.SelectedIndex = 0;
                dialog.Controls.Add(microphoneBox);

                Label microphoneNote = new Label();
                microphoneNote.Text = "Выбирайте микрофон по индексу: одинаковые SHUNCCM от двух камер отображаются раздельно. Обработка локальная.";
                microphoneNote.Location = new Point(18, 434);
                microphoneNote.Size = new Size(530, 32);
                microphoneNote.ForeColor = MutedColor;
                dialog.Controls.Add(microphoneNote);

                Button save = MakeButton("Сохранить", Color.FromArgb(20, 124, 169), 110);
                save.Location = new Point(310, 495);
                save.DialogResult = DialogResult.OK;
                dialog.Controls.Add(save);

                Button cancel = MakeButton("Отмена", Color.FromArgb(48, 67, 88), 100);
                cancel.Location = new Point(430, 495);
                cancel.DialogResult = DialogResult.Cancel;
                dialog.Controls.Add(cancel);

                dialog.AcceptButton = save;
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    if (!urlBox.Text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !urlBox.Text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show(this, "Адрес API должен начинаться с http:// или https://.", "Проверка настроек", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }

                    koboldUrl = urlBox.Text.Trim();
                    apiKey = keyBox.Text.Trim();
                    requestTimeoutMs = Decimal.ToInt32(timeoutBox.Value) * 1000;
                    maxTokens = Decimal.ToInt32(tokenBox.Value);
                    autoRunNotepad = true;
                    speechEnabled = speechCheck.Checked;
                    speechRate = Decimal.ToInt32(rateBox.Value);
                    speechVolume = Decimal.ToInt32(volumeBox.Value);
                    string selectedVoice = Convert.ToString(voiceBox.SelectedItem);
                    preferredVoiceName = selectedVoice == null || selectedVoice.StartsWith("Автоматически", StringComparison.OrdinalIgnoreCase) ? "" : selectedVoice;
                    if (microphoneBox.SelectedItem != null && !Convert.ToString(microphoneBox.SelectedItem).StartsWith("Устройства записи", StringComparison.OrdinalIgnoreCase))
                    {
                        string selectedEntry = Convert.ToString(microphoneBox.SelectedItem);
                        int separator = selectedEntry.IndexOf('|');
                        if (separator > 0)
                        {
                            int parsedIndex;
                            if (Int32.TryParse(selectedEntry.Substring(0, separator).Trim(), out parsedIndex))
                                preferredMicrophoneIndex = parsedIndex;
                            preferredMicrophoneName = selectedEntry.Substring(separator + 1).Trim();
                        }
                        else preferredMicrophoneName = selectedEntry;
                    }

                    try
                    {
                        SaveConfig();
                        InitializeSpeech();
                        UpdateVoiceButton();
                        AddMessage("СИСТЕМА", "Настройки сохранены.", MutedColor);
                        if (speechEnabled && !speechAvailable)
                            MessageBox.Show(this, "Русский голос не найден. Установите RHVoice SAPI 5 по ссылке в настройках и перезапустите JARVIS.",
                                "Голосовой модуль", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        CheckModelAsync();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, "Не удалось сохранить настройки: " + ex.Message, "JARVIS", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                }
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try
            {
                if (disciplineTracker != null)
                {
                    disciplineTracker.Dispose();
                    disciplineTracker = null;
                }
            }
            catch { }
            try
            {
                voiceStopRequested = true;
                wakeStopRequested = true;
                bool workerStopped = true;
                if (voiceThread != null && voiceThread.IsAlive) workerStopped = voiceThread.Join(3000) && workerStopped;
                if (wakeThread != null && wakeThread.IsAlive) workerStopped = wakeThread.Join(3000) && workerStopped;
                if (workerStopped)
                {
                    lock (voskModelLock)
                    {
                        if (voskModelHandle != IntPtr.Zero)
                        {
                            try { VoskOffline.FreeModel(voskModelHandle); } catch { }
                            voskModelHandle = IntPtr.Zero;
                        }
                    }
                }
            }
            catch { }
            try
            {
                if (speechSynthesizer != null)
                {
                    speechSynthesizer.SpeakAsyncCancelAll();
                    speechSynthesizer.Dispose();
                    speechSynthesizer = null;
                }
            }
            catch { }
            try
            {
                if (soundMonitorTimer != null)
                {
                    soundMonitorTimer.Stop();
                    soundMonitorTimer.Dispose();
                    soundMonitorTimer = null;
                }
            }
            catch { }
            try
            {
                if (chatAutoHideTimer != null)
                {
                    chatAutoHideTimer.Stop();
                    chatAutoHideTimer.Dispose();
                    chatAutoHideTimer = null;
                }
            }
            catch { }
            base.OnFormClosed(e);
        }
    }

    internal sealed class LeftScrollRichTextBox : RichTextBox
    {
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x00004000; // WS_EX_LEFTSCROLLBAR
                return parameters;
            }
        }
    }

    // Glass-core visualizer: a glossy transparent PNG core, subtle orbital rings,
    // and soft breathing pulses while RHVoice is speaking. The animated work is
    // deliberately lightweight for older Windows 7 hardware.
    internal sealed class OrbitalVisualizer : Panel
    {
        private readonly System.Windows.Forms.Timer animationTimer;
        private Bitmap glassCore;
        private float angle;
        private float phase;
        private bool speaking;
        private bool listening;
        private bool thinking;

        public bool Speaking
        {
            get { return speaking; }
            set
            {
                if (speaking == value) return;
                speaking = value;
                Invalidate();
            }
        }

        public bool Listening
        {
            get { return listening; }
            set
            {
                if (listening == value) return;
                listening = value;
                Invalidate();
            }
        }

        public bool Thinking
        {
            get { return thinking; }
            set
            {
                if (thinking == value) return;
                thinking = value;
                Invalidate();
            }
        }

        public OrbitalVisualizer()
        {
            BackColor = Color.FromArgb(4, 10, 20);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            try
            {
                string imagePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "assets\\jarvis_glass_core.png");
                if (File.Exists(imagePath))
                {
                    using (Image loaded = Image.FromFile(imagePath))
                        glassCore = new Bitmap(loaded);
                }
            }
            catch
            {
                glassCore = null;
            }

            animationTimer = new System.Windows.Forms.Timer();
            animationTimer.Interval = 48; // ~20 FPS keeps GDI+ light on Core 2 Duo.
            animationTimer.Tick += delegate
            {
                angle += speaking ? 1.65F : (thinking ? 0.18F : (listening ? 0.95F : 0.42F));
                if (angle >= 360F) angle -= 360F;
                phase += speaking ? 0.25F : (thinking ? 0.035F : (listening ? 0.15F : 0.055F));
                if (phase >= 6.28318F) phase -= 6.28318F;
                Invalidate();
            };
            animationTimer.Start();
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (SolidBrush background = new SolidBrush(BackColor))
                e.Graphics.FillRectangle(background, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (ClientSize.Width < 10 || ClientSize.Height < 10) return;

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;

            float cx = ClientSize.Width / 2F;
            float cy = ClientSize.Height * 0.445F;
            float diameter = Math.Min(500F, Math.Min(ClientSize.Width * 0.64F,
                ClientSize.Height * 0.91F));
            if (diameter < 190F) diameter = Math.Min(250F, Math.Min(ClientSize.Width * 0.78F,
                ClientSize.Height * 0.72F));

            float wave = (float)(0.5 + 0.5 * Math.Sin(phase * 2.0F));
            float breathe = speaking ? wave : (thinking ? 0.25F + 0.35F * wave : (listening ? 0.35F + 0.65F * wave : 0.12F + 0.08F * wave));
            float scale = speaking ? 1.0F + 0.026F * wave : (thinking ? 1.0F + 0.006F * wave : (listening ? 1.0F + 0.012F * wave : 1.0F));
            float d = diameter * scale;

            // Wide, faint cyan halo behind the glass element.
            RectangleF haloRect = new RectangleF(cx - d * 0.76F, cy - d * 0.76F,
                d * 1.52F, d * 1.52F);
            using (GraphicsPath haloPath = new GraphicsPath())
            {
                haloPath.AddEllipse(haloRect);
                using (PathGradientBrush halo = new PathGradientBrush(haloPath))
                {
                    int haloAlpha = speaking ? (int)(32 + 34 * wave) : (thinking ? 38 : (listening ? 32 : 18));
                    halo.CenterColor = thinking ? Color.FromArgb(haloAlpha, 38, 190, 125) :
                        Color.FromArgb(haloAlpha, 20, 137, 220);
                    halo.SurroundColors = new Color[] { Color.FromArgb(0, 3, 12, 25) };
                    g.FillPath(halo, haloPath);
                }
            }

            // Two thin orbital tracks behind the sphere add depth without clutter.
            int orbitAlpha = speaking ? (int)(58 + 45 * wave) : (thinking ? 92 : (listening ? 68 : 38));
            using (Pen orbitA = new Pen(thinking ? Color.FromArgb(orbitAlpha, 55, 205, 135) : Color.FromArgb(orbitAlpha, 35, 155, 221), 1.15F))
            using (Pen orbitB = new Pen(thinking ? Color.FromArgb(Math.Max(18, orbitAlpha - 20), 105, 225, 165) : Color.FromArgb(Math.Max(18, orbitAlpha - 20), 88, 195, 235), 0.8F))
            using (Pen orbitHighlight = new Pen(Color.FromArgb(speaking ? 95 : (thinking ? 75 : 48),
                100, thinking ? 240 : 221, thinking ? 165 : 255), 1.0F))
            {
                DrawRotatedEllipse(g, orbitA, cx, cy, d * 1.38F, d * 0.46F, angle * 0.72F);
                DrawRotatedEllipse(g, orbitB, cx, cy, d * 1.30F, d * 0.34F, -angle * 0.53F + 42F);
                if (speaking || listening || thinking)
                    DrawRotatedEllipse(g, orbitHighlight, cx, cy, d * 1.48F, d * 0.24F, angle * 0.33F + 18F);
            }

            // Expanding outline ripples while the assistant speaks/listens.
            if (speaking || listening || thinking)
            {
                for (int i = 0; i < 3; i++)
                {
                    float t = (phase / 6.28318F + i * 0.34F) % 1.0F;
                    float rippleRadius = d * (0.56F + 0.22F * t);
                    int alpha = (int)((speaking ? 70 : (thinking ? 52 : 42)) * (1.0F - t) * breathe);
                    if (alpha < 5) continue;
                    using (Pen ripple = new Pen(thinking ? Color.FromArgb(Math.Min(120, alpha), 65, 220, 145) :
                        Color.FromArgb(Math.Min(120, alpha), 45, 190, 245), speaking ? 1.35F : 0.8F))
                    {
                        g.DrawEllipse(ripple, cx - rippleRadius, cy - rippleRadius,
                            rippleRadius * 2F, rippleRadius * 2F);
                    }
                }
            }

            // The glossy glass-core artwork is transparent outside the rim.
            if (glassCore != null)
            {
                RectangleF destination = new RectangleF(cx - d * 0.5F, cy - d * 0.5F, d, d);
                float opacity = speaking ? Math.Min(1.0F, 0.92F + 0.08F * wave) :
                    (listening ? 0.93F : 0.90F);
                using (ImageAttributes attributes = new ImageAttributes())
                {
                    ColorMatrix matrix = new ColorMatrix();
                    matrix.Matrix00 = 1F;
                    matrix.Matrix11 = 1F;
                    matrix.Matrix22 = 1F;
                    matrix.Matrix33 = opacity;
                    matrix.Matrix44 = 1F;
                    attributes.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
                    g.DrawImage(glassCore, Rectangle.Round(destination), 0, 0,
                        glassCore.Width, glassCore.Height, GraphicsUnit.Pixel, attributes);
                }
            }
            else
            {
                DrawFallbackCore(g, cx, cy, d, speaking, wave, thinking);
            }

            // A discreet status line below the orb; the center itself remains uncluttered.
            string stateText = speaking ? "J.A.R.V.I.S.  /  SPEAKING" :
                (thinking ? "J.A.R.V.I.S.  /  THINKING" :
                (listening ? "J.A.R.V.I.S.  /  LISTENING" : "J.A.R.V.I.S.  /  LOCAL CORE"));
            using (Font statusFont = new Font("Segoe UI", 8.0F, FontStyle.Bold))
            using (SolidBrush statusBrush = new SolidBrush(Color.FromArgb(
                speaking ? 205 : (thinking ? 205 : (listening ? 175 : 118)),
                105, thinking ? 220 : 194, thinking ? 160 : 225)))
            using (StringFormat centered = new StringFormat())
            {
                centered.Alignment = StringAlignment.Center;
                centered.LineAlignment = StringAlignment.Center;
                g.DrawString(stateText, statusFont, statusBrush,
                    new RectangleF(cx - 150F, cy + d * 0.57F, 300F, 22F), centered);
            }
        }

        private static void DrawFallbackCore(Graphics g, float cx, float cy, float d,
            bool isSpeaking, float wave, bool isThinking)
        {
            RectangleF rect = new RectangleF(cx - d * 0.5F, cy - d * 0.5F, d, d);
            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddEllipse(rect);
                using (PathGradientBrush fill = new PathGradientBrush(path))
                {
                    fill.CenterColor = Color.FromArgb(255, 11, 33, 65);
                    fill.SurroundColors = new Color[] { Color.FromArgb(255, 3, 13, 28) };
                    g.FillPath(fill, path);
                }
            }
            int alpha = isSpeaking ? (int)(165 + 70 * wave) : 125;
            using (Pen rim = new Pen(isThinking ? Color.FromArgb(alpha, 75, 220, 145) :
                Color.FromArgb(alpha, 89, 208, 255), isSpeaking ? 3F : 2F))
            using (Pen inner = new Pen(isThinking ? Color.FromArgb(alpha / 2, 125, 235, 170) :
                Color.FromArgb(alpha / 2, 116, 221, 255), 1F))
            {
                g.DrawEllipse(rim, rect);
                g.DrawEllipse(inner, cx - d * 0.455F, cy - d * 0.455F, d * 0.91F, d * 0.91F);
            }
        }

        private static void DrawRotatedEllipse(Graphics g, Pen pen, float cx, float cy,
            float width, float height, float rotation)
        {
            GraphicsState state = g.Save();
            try
            {
                g.TranslateTransform(cx, cy);
                g.RotateTransform(rotation);
                g.DrawEllipse(pen, -width / 2F, -height / 2F, width, height);
            }
            finally { g.Restore(state); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (animationTimer != null)
                {
                    animationTimer.Stop();
                    animationTimer.Dispose();
                }
                if (glassCore != null)
                {
                    glassCore.Dispose();
                    glassCore = null;
                }
            }
            base.Dispose(disposing);
        }
    }

}
