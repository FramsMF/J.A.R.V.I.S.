using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace JarvisDesktop
{
    // Локальный GitHub-style трекер дисциплины. Каждая подтверждённая проверка = contribution.
    internal sealed class DisciplineTracker : IDisposable
    {
        private readonly Form owner;
        private readonly string dataPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "discipline.json");
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Dictionary<string, int> work = new Dictionary<string, int>();
        private readonly Dictionary<string, int> exercise = new Dictionary<string, int>();
        private readonly Timer timer = new Timer();
        private readonly Random random = new Random();
        private DateTime nextCheck;
        private DateTime lastCheck = DateTime.MinValue;
        private DateTime lastEvening = DateTime.MinValue;
        private Form calendar;
        private int shownYear = DateTime.Today.Year;
        private bool disposed;

        public DisciplineTracker(Form owner)
        {
            this.owner = owner;
            Load();
            ScheduleNext();
            timer.Interval = 30000;
            timer.Tick += delegate { CheckSchedule(); };
        }

        public void Start() { timer.Start(); }

        public void Dispose()
        {
            disposed = true;
            timer.Stop();
            timer.Dispose();
            if (calendar != null && !calendar.IsDisposed) calendar.Close();
        }

        public void ShowCalendar()
        {
            if (calendar != null && !calendar.IsDisposed)
            {
                calendar.WindowState = FormWindowState.Normal;
                calendar.Activate();
                return;
            }
            calendar = new Form();
            calendar.Text = "J.A.R.V.I.S. — Contributions";
            calendar.StartPosition = FormStartPosition.CenterParent;
            calendar.Size = new Size(1040, 790);
            calendar.MinimumSize = new Size(900, 650);
            calendar.BackColor = Color.FromArgb(13, 17, 23);
            calendar.ForeColor = Color.FromArgb(201, 209, 217);
            calendar.Font = new Font("Segoe UI", 9F);
            calendar.FormClosed += delegate { calendar = null; };

            Panel top = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Color.FromArgb(22, 27, 34) };
            Label title = new Label { Text = "Activity overview", Font = new Font("Segoe UI", 15F, FontStyle.Bold), ForeColor = Color.FromArgb(230, 237, 243), AutoSize = true, Location = new Point(18, 12) };
            top.Controls.Add(title);
            Button prev = new Button { Text = "‹", Width = 34, Height = 30, Location = new Point(820, 11), FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(33, 38, 45) };
            Button next = new Button { Text = "›", Width = 34, Height = 30, Location = new Point(858, 11), FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(33, 38, 45) };
            Label year = new Label { Text = shownYear.ToString(), AutoSize = true, Location = new Point(900, 17), ForeColor = Color.White };
            prev.Click += delegate { shownYear--; year.Text = shownYear.ToString(); calendar.Invalidate(); };
            next.Click += delegate { if (shownYear < DateTime.Today.Year) shownYear++; year.Text = shownYear.ToString(); calendar.Invalidate(); };
            top.Controls.Add(prev); top.Controls.Add(next); top.Controls.Add(year);
            calendar.Controls.Add(top);

            Panel content = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(13, 17, 23) };
            content.Paint += DrawCalendar;
            calendar.Controls.Add(content);
            content.BringToFront();
            top.BringToFront();
            calendar.Show(owner);
        }

        private void DrawCalendar(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            int left = 58, cell = 11, gap = 3, step = cell + gap, top = 68;
            DrawYear(g, left, top, cell, gap, shownYear, work, Color.FromArgb(14, 68, 41), Color.FromArgb(0, 109, 50), Color.FromArgb(38, 166, 65), Color.FromArgb(57, 211, 83), "Development / projects");
            int secondTop = top + 164;
            DrawYear(g, left, secondTop, cell, gap, shownYear, exercise, Color.FromArgb(80, 25, 55), Color.FromArgb(135, 30, 78), Color.FromArgb(219, 39, 119), Color.FromArgb(244, 114, 182), "Exercise");
            DrawLines(g, 58, secondTop + 170, Math.Max(650, ((DateTime.IsLeapYear(shownYear) ? 366 : 365) / 7) * step), work, exercise, shownYear);
        }

        private void DrawYear(Graphics g, int left, int top, int cell, int gap, int year, Dictionary<string,int> data,
            Color c1, Color c2, Color c3, Color c4, string heading)
        {
            int step = cell + gap;
            using (Font f = new Font("Segoe UI", 9F, FontStyle.Bold))
            using (Brush b = new SolidBrush(Color.FromArgb(201,209,217))) g.DrawString(heading, f, b, left, top - 20);
            DateTime first = new DateTime(year,1,1);
            int offset = ((int)first.DayOfWeek + 6) % 7;
            int days = DateTime.IsLeapYear(year) ? 366 : 365;
            using (Brush blank = new SolidBrush(Color.FromArgb(22,27,34)))
            using (Pen border = new Pen(Color.FromArgb(13,17,23)))
            {
                for (int d=0; d<days; d++)
                {
                    DateTime date=first.AddDays(d);
                    int col=(offset+d)/7, row=(offset+d)%7;
                    int count; data.TryGetValue(date.ToString("yyyy-MM-dd"),out count);
                    Color color=count<=0?Color.FromArgb(22,27,34):count==1?c1:count==2?c2:count<=4?c3:c4;
                    Rectangle r=new Rectangle(left+col*step,top+row*step,cell,cell);
                    using(Brush br=new SolidBrush(color)) g.FillRectangle(br,r);
                    g.DrawRectangle(border,r);
                    if (count>0) r.ToString();
                }
            }
            using(Font mf=new Font("Segoe UI",7F))
            using(Brush mb=new SolidBrush(Color.FromArgb(139,148,158)))
            {
                for(int m=1;m<=12;m++)
                {
                    DateTime dt=new DateTime(year,m,1);
                    int col=(offset+(dt-first).Days)/7;
                    g.DrawString(dt.ToString("MMM",CultureInfo.InvariantCulture),mf,mb,left+col*step,top-14);
                }
            }
            using(Font df=new Font("Segoe UI",7F))
            using(Brush db=new SolidBrush(Color.FromArgb(139,148,158)))
            {
                g.DrawString("Mon",df,db,12,top+step*1);
                g.DrawString("Wed",df,db,12,top+step*3);
                g.DrawString("Fri",df,db,12,top+step*5);
            }
        }

        private void DrawLines(Graphics g, int x, int y, int width, Dictionary<string,int> a, Dictionary<string,int> b, int year)
        {
            using(Font f=new Font("Segoe UI",9F,FontStyle.Bold))
            using(Brush t=new SolidBrush(Color.FromArgb(201,209,217)))
                g.DrawString("Activity trend  •  green: projects   pink: exercise",f,t,x,y-18);
            int days=DateTime.IsLeapYear(year)?366:365;
            int max=1;
            for(int i=0;i<days;i++){string k=new DateTime(year,1,1).AddDays(i).ToString("yyyy-MM-dd");int v;a.TryGetValue(k,out v);max=Math.Max(max,v);b.TryGetValue(k,out v);max=Math.Max(max,v);}
            int plotW=Math.Min(width,850), plotH=78;
            using(Pen grid=new Pen(Color.FromArgb(48,54,61)))
            using(Pen p1=new Pen(Color.FromArgb(57,211,83),2F))
            using(Pen p2=new Pen(Color.FromArgb(244,114,182),2F))
            {
                for(int j=0;j<3;j++)g.DrawLine(grid,x,y+j*plotH/2,x+plotW,y+j*plotH/2);
                PointF? last1=null,last2=null;
                for(int i=0;i<days;i++)
                {
                    string k=new DateTime(year,1,1).AddDays(i).ToString("yyyy-MM-dd");int v1,v2;a.TryGetValue(k,out v1);b.TryGetValue(k,out v2);
                    float px=x+(float)i/(days-1)*plotW;
                    PointF q1=new PointF(px,y+plotH-(float)v1/max*plotH), q2=new PointF(px,y+plotH-(float)v2/max*plotH);
                    if(last1.HasValue)g.DrawLine(p1,last1.Value,q1); if(last2.HasValue)g.DrawLine(p2,last2.Value,q2);
                    last1=q1;last2=q2;
                }
            }
        }

        private void CheckSchedule()
        {
            if (disposed || owner.IsDisposed) return;
            DateTime now=DateTime.Now;
            if(now.Hour>=21 && lastEvening.Date!=now.Date)
            {
                lastEvening=now.Date;
                AskEvening();
                Save();
                return;
            }
            if(now>=nextCheck && now.Hour>=9 && now.Hour<21)
            {
                lastCheck=now;
                ScheduleNext();
                AskNow();
            }
        }

        private void ScheduleNext()
        {
            nextCheck=DateTime.Now.AddHours(3);
            if(nextCheck.Hour>=21)
                nextCheck=DateTime.Today.AddDays(1).AddHours(9).AddMinutes(random.Next(0,31));
        }

        private void AskNow()
        {
            if(owner.WindowState == FormWindowState.Minimized)
                owner.WindowState = FormWindowState.Normal;
            owner.Activate();
            using(ActivityPrompt prompt=new ActivityPrompt("Как прошли последние несколько часов? Чем ты занималась?"))
            {
                if(prompt.ShowDialog(owner)==DialogResult.OK) RegisterAnswer(prompt.Answer,false);
            }
        }

        private void AskEvening()
        {
            using(ActivityPrompt prompt=new ActivityPrompt("Итог дня: чем ты сегодня занималась? Если полезных занятий не было, просто напиши об этом."))
            {
                if(prompt.ShowDialog(owner)==DialogResult.OK) RegisterAnswer(prompt.Answer,true);
            }
        }

        private void RegisterAnswer(string answer,bool evening)
        {
            string text=(answer??"").ToLowerInvariant();
            bool isWork=ContainsAny(text,"кейд","kade","android","андроид","код","программ","разработ","jarvis","джарвис","ballomania","балломания","проект");
            bool isExercise=ContainsAny(text,"упражнен","тренир","зарядк","присед","отжим","растяж","спорт","йог");
            string key=DateTime.Today.ToString("yyyy-MM-dd");
            if(isWork) Increment(work,key);
            if(isExercise) Increment(exercise,key);
            if(isWork||isExercise)
                MessageBox.Show(owner,"Отметка добавлена в календарь дисциплины.","J.A.R.V.I.S.",MessageBoxButtons.OK,MessageBoxIcon.Information);
            else if(evening)
                MessageBox.Show(owner,"Сегодня без отметок. День останется серым.","J.A.R.V.I.S.",MessageBoxButtons.OK,MessageBoxIcon.Information);
            Save();
            if(calendar!=null&&!calendar.IsDisposed)calendar.Invalidate(true);
        }

        private bool ContainsAny(string value,params string[] terms)
        { foreach(string t in terms)if(value.Contains(t))return true;return false; }

        private void Increment(Dictionary<string,int> data,string key)
        { int n;data.TryGetValue(key,out n);data[key]=n+1; }

        private void Load()
        {
            try
            {
                if(!File.Exists(dataPath))return;
                Dictionary<string,object> root=json.Deserialize<Dictionary<string,object>>(File.ReadAllText(dataPath,Encoding.UTF8));
                ReadMap(root,"work",work);ReadMap(root,"exercise",exercise);
                object v;if(root.TryGetValue("lastEvening",out v))DateTime.TryParse(Convert.ToString(v),out lastEvening);
                if(root.TryGetValue("lastCheck",out v))DateTime.TryParse(Convert.ToString(v),out lastCheck);
            }catch{}
        }
        private void ReadMap(Dictionary<string,object> root,string name,Dictionary<string,int> target)
        {
            object obj;if(!root.TryGetValue(name,out obj))return;
            Dictionary<string,object> map=obj as Dictionary<string,object>;if(map==null)return;
            foreach(KeyValuePair<string,object> p in map){int n;if(Int32.TryParse(Convert.ToString(p.Value),out n)&&n>0)target[p.Key]=n;}
        }
        private void Save()
        {
            try
            {
                Dictionary<string,object> root=new Dictionary<string,object>();
                root["work"]=work;root["exercise"]=exercise;
                root["lastEvening"]=lastEvening.ToString("o");root["lastCheck"]=lastCheck.ToString("o");
                string tmp=dataPath+".tmp";File.WriteAllText(tmp,json.Serialize(root),new UTF8Encoding(false));
                if(File.Exists(dataPath))File.Delete(dataPath);File.Move(tmp,dataPath);
            }catch{}
        }
    }

    internal sealed class ActivityPrompt : Form
    {
        private TextBox answerBox;
        public string Answer { get { return answerBox.Text.Trim(); } }
        public ActivityPrompt(string question)
        {
            Text="J.A.R.V.I.S. — проверка активности";
            StartPosition=FormStartPosition.CenterParent;FormBorderStyle=FormBorderStyle.FixedDialog;
            MaximizeBox=false;MinimizeBox=false;ShowInTaskbar=false;ClientSize=new Size(480,190);
            BackColor=Color.FromArgb(17,29,45);ForeColor=Color.White;Font=new Font("Segoe UI",10F);
            Label q=new Label{Text=question,Location=new Point(18,18),Size=new Size(440,48),ForeColor=Color.White};
            Controls.Add(q);
            answerBox=new TextBox{Location=new Point(18,76),Size=new Size(440,28)};
            Controls.Add(answerBox);
            Button ok=new Button{Text="Ответить",Location=new Point(280,128),Size=new Size(88,32),DialogResult=DialogResult.OK};
            Button skip=new Button{Text="Позже",Location=new Point(370,128),Size=new Size(88,32),DialogResult=DialogResult.Cancel};
            Controls.Add(ok);Controls.Add(skip);AcceptButton=ok;CancelButton=skip;
        }
    }
}
