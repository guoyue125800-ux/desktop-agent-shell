using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Windows.Automation;
using System.Speech.Recognition;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PortalAgent
{
    public partial class HostForm : Form
    {
        private WebView2 web;
        private static string DataDir { get { return UserWorkspace.Current.DataRoot; } }
        private static readonly string AppDir = @"D:\DesktopAgent";
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private Process imConnectorProc;
        private string imConnectorState = "未接通";
        private string imConnectorDetail = "未接通：还没填企业通讯智能机器人 Bot ID/Secret";
        private readonly object imConnectorLock = new object();
        private NotifyIcon tray;
        private SpeechRecognitionEngine voiceEngine;
        private readonly object voiceLock = new object();

        public HostForm()
        {
            Text = "Desktop Agent · 桌面 Agent";
            Width = 1520; Height = 960;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-1880, 40);
            BackColor = ColorTranslator.FromHtml("#F6F6F3");
            try { string ico = Path.Combine(AppDir, "portal.ico"); if (File.Exists(ico)) Icon = new Icon(ico); } catch { }
            MinimumSize = new Size(1100, 700);
            json.MaxJsonLength = 64 * 1024 * 1024;
            web = new WebView2();
            web.Dock = DockStyle.Fill;
            web.DefaultBackgroundColor = ColorTranslator.FromHtml("#F6F6F3");
            Controls.Add(web);
            Load += async (s, e) =>
            {
                try
                {
                    Directory.CreateDirectory(DataDir);
                    var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DataDir, "WebView2"));
                    await web.EnsureCoreWebView2Async(env);
                    web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    web.CoreWebView2.WebMessageReceived += OnMessage;
                    string html = Path.Combine(AppDir, "ui", "index.html");
                    web.CoreWebView2.Navigate(new Uri(html).AbsoluteUri);
                    try {
                        tray = new NotifyIcon();
                        string ico2 = Path.Combine(AppDir, "portal.ico");
                        if (File.Exists(ico2)) tray.Icon = new Icon(ico2);
                        tray.Text = "Desktop Agent · 桌面 Agent";
                        tray.Visible = true;
                    } catch { }
                    StartImConnectorBot();
                    try {
                        string flag = Path.Combine(DataDir, "probe-experts.flag");
                        if (File.Exists(flag)) File.Delete(flag); // legacy offscreen probe disabled
                    } catch { }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("WebView2 初始化失败：" + ex.Message, "Desktop Agent");
                }
            };
        }


        // ===== TeamChat local relay bridge (User's own org/bot, .\relay) =====
        private Dictionary<string, object> TeamChatStatus()
        {
            string cache = @"E:\AppCache\TeamChatRelay";
            bool proc = false;
            try { proc = Process.GetProcessesByName("python").Length > 0 || Process.GetProcessesByName("pythonw").Length > 0; } catch { }
            string lastConn = "", lastDisc = "", inbox = "";
            try
            {
                string logp = Path.Combine(cache, "relay.log");
                if (File.Exists(logp))
                {
                    string[] lines;
                    using (var fs = new FileStream(logp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                        lines = sr.ReadToEnd().Split('\n');
                    for (int i = lines.Length - 1; i >= 0 && (lastConn == "" || lastDisc == ""); i--)
                    {
                        if (lastConn == "" && lines[i].Contains(" connected to wss://")) lastConn = lines[i].Substring(0, Math.Min(19, lines[i].Length));
                        if (lastDisc == "" && lines[i].Contains(" disconnected to wss://")) lastDisc = lines[i].Substring(0, Math.Min(19, lines[i].Length));
                    }
                }
                string ib = Path.Combine(cache, "inbox.jsonl");
                if (File.Exists(ib))
                {
                    string[] ls = File.ReadAllLines(ib, Encoding.UTF8);
                    int from = Math.Max(0, ls.Length - 20);
                    inbox = string.Join("\n", ls, from, ls.Length - from);
                }
            }
            catch { }
            bool connected = proc && lastConn != "" && string.Compare(lastConn, lastDisc) >= 0;
            string detail = connected
                ? "已接通：本地中继长连接在线（最近连接 " + lastConn + "），桌面端可看收件箱、发测试到你的团队通讯群；机器人大脑密钥文件未填，@机器人会提示大脑未接通"
                : (proc ? "中继进程在跑但长连接状态未确认（最近连接 " + (lastConn == "" ? "无" : lastConn) + "）"
                        : "未接通：本地中继进程未运行（计划任务 TeamChatRelay 登录自启，可手动启动）");
            return new Dictionary<string, object> {
                { "state", connected ? "已接通" : "未接通" }, { "detail", detail },
                { "proc", proc }, { "lastConn", lastConn }, { "inbox", inbox } };
        }

        private string RunTeamChatRelay(string arg, int timeoutMs)
        {
            var psi = new ProcessStartInfo(@"D:\TeamChatRelay\venv\Scripts\python.exe",
                "-u \".\relay\team_chat_relay.py\" " + arg)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            using (var p = Process.Start(psi))
            {
                string outp = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new Exception("团队通讯中继调用超时"); }
                return outp;
            }
        }

        // ===== Desktop Agent web (product-internal): own WebView2 window, User logs in himself, no token extraction =====
        private Form portalWebForm;
        private WebView2 portalWebView;
        private CoreWebView2Environment portalEnv;
        private readonly List<WebView2> portalPool = new List<WebView2>();
        private bool portalWebReady;
        // LEGACY offscreen Desktop Agent web driver: disabled by default and unreachable from active UI/message routes.
        // Company model/expert calls must use CompanyGatewayProvider (Host.Native.cs).
        private static readonly bool LegacyOffscreenWebEnabled = false;
        private string OpenPortalWeb(bool show = false)
        {
            if (!LegacyOffscreenWebEnabled)
                return "Desktop Agent 离屏网页驱动已禁用；外部模型/专家必须走原生接口（待官方开通）";
            try
            {
                if (portalWebForm != null && !portalWebForm.IsDisposed)
                {
                    if (show) { portalWebForm.Opacity = 1; portalWebForm.Location = new Point(-1820, 60); portalWebForm.Show(); portalWebForm.BringToFront(); }
                    else { portalWebForm.Opacity = 1; portalWebForm.Location = new Point(-1880, 40); if (!portalWebForm.Visible) portalWebForm.Show(); this.BringToFront(); }
                    return null;
                }
                portalWebForm = new Form
                {
                    Text = "Desktop Agent 网页端 · 登录/人工查看（临时，不代表原生接口）",
                    Width = 1400, Height = 900,
                    StartPosition = FormStartPosition.Manual,
                    Location = show ? new Point(-1820, 60) : new Point(-1880, 40),
                    Opacity = 1,
                    ShowInTaskbar = false,
                    BackColor = ColorTranslator.FromHtml("#F6F6F3")
                };
                var wv = new WebView2 { Dock = DockStyle.Fill };
                portalWebView = wv;
                portalWebForm.Controls.Add(wv);
                portalWebForm.Load += async (s, e) =>
                {
                    try
                    {
                        var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DataDir, "WebView2-Portal"));
                        portalEnv = env;
                        await wv.EnsureCoreWebView2Async(env);
                        wv.CoreWebView2.NavigationCompleted += (s2, e2) => { portalWebReady = e2.IsSuccess; };
                        wv.CoreWebView2.Navigate("https://example.com/");
                    }
                    catch (Exception ex) { MessageBox.Show("Desktop Agent 网页端打开失败：" + ex.Message, "Desktop Agent"); }
                };
                portalWebForm.Show();
                if (!show) this.BringToFront();
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        private void Reply(string id, object payload)
        {
            string body = json.Serialize(payload);
            string script = "window.__bridgeReply && window.__bridgeReply(" + json.Serialize(id) + "," + body + ");";
            if (web.CoreWebView2 != null) web.CoreWebView2.ExecuteScriptAsync(script);
        }

        private void StreamChunk(string id, string chunk)
        {
            string script = "window.__bridgeStream && window.__bridgeStream(" + json.Serialize(id) + "," + json.Serialize(chunk) + ");";
            if (web.CoreWebView2 != null) web.CoreWebView2.ExecuteScriptAsync(script);
        }

        private string ReadData(string name)
        {
            string p = Path.Combine(DataDir, name);
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : "";
        }

        private Dictionary<string, object> ReadConfig()
        {
            try
            {
                string t = ReadData("config.json");
                if (string.IsNullOrEmpty(t)) return new Dictionary<string, object>();
                return json.Deserialize<Dictionary<string, object>>(t) ?? new Dictionary<string, object>();
            }
            catch { return new Dictionary<string, object>(); }
        }

        private void WriteConfig(Dictionary<string, object> cfg)
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(Path.Combine(DataDir, "config.json"), json.Serialize(cfg), Encoding.UTF8);
        }

        private string GetKey()
        {
            var cfg = ReadConfig();
            if (!cfg.ContainsKey("deepseekKeyEnc")) return null;
            byte[] dec = ProtectedData.Unprotect(
                Convert.FromBase64String(Convert.ToString(cfg["deepseekKeyEnc"])),
                null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec);
        }

        private static string S(Dictionary<string, object> m, string k)
        {
            return m.ContainsKey(k) && m[k] != null ? Convert.ToString(m[k]) : "";
        }

        private void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string raw = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(raw)) return;
            Dictionary<string, object> msg;
            try { msg = json.Deserialize<Dictionary<string, object>>(raw); }
            catch { return; }
            string id = S(msg, "id");
            string action = S(msg, "action");
            try
            {
                switch (action)
                {
                    case "loadData":
                        {
                            var cfg = ReadConfig();
                            Reply(id, new Dictionary<string, object> {
                                { "memory", ReadData("memory.json") },
                                { "spaces", ReadData("spaces.json") },
                                { "plans", ReadData("plans.json") },
                                { "apps", ReadData("apps.json") },
                                { "sessions", ReadData("sessions.json") },
                                { "reports", ReadData("reports.json") },
                                { "brain", ReadData("brain.json") },
                                { "hasDeepSeekKey", cfg.ContainsKey("deepseekKeyEnc") },
                                { "dsModel", cfg.ContainsKey("dsModel") ? Convert.ToString(cfg["dsModel"]) : "deepseek-flash" },
                                { "uiModel", cfg.ContainsKey("uiModel") ? Convert.ToString(cfg["uiModel"]) : "" },
                                { "kbStatus", ReadData("kb\\status.json") },
                                { "fast", cfg.ContainsKey("fast") ? cfg["fast"] : null },
                                { "theme", cfg.ContainsKey("theme") ? Convert.ToString(cfg["theme"]) : "warm" },
                                { "imConnectorState", imConnectorState },
                                { "imConnectorDetail", imConnectorDetail },
                                { "hasImConnectorCreds", cfg.ContainsKey("imConnectorBotIdEnc") && cfg.ContainsKey("imConnectorSecretEnc") },
                                { "imConnectorInbox", ReadData("imConnector-inbox.json") },
                                { "skills", ReadData("skills.json") }
                            });
                        }
                        break;
                    case "saveFile":
                        {
                            string name = Path.GetFileName(S(msg, "name"));
                            var allow = new HashSet<string> { "memory.json", "spaces.json", "plans.json", "apps.json", "sessions.json", "reports.json", "brain.json" };
                            if (!allow.Contains(name)) { Reply(id, new Dictionary<string, object> { { "error", "不允许写这个文件" } }); break; }
                            Directory.CreateDirectory(DataDir);
                            File.WriteAllText(Path.Combine(DataDir, name), S(msg, "content"), Encoding.UTF8);
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "detect":
                        {
                            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var p in Process.GetProcesses()) { try { names.Add(p.ProcessName); } catch { } }
                            Reply(id, new Dictionary<string, object> {
                                { "imConnector", names.Contains("WXWork") },
                                { "wechat", names.Contains("WeChat") || names.Contains("Weixin") },
                                { "link", names.Contains("Link") || names.Contains("homelink") || names.Contains("APlus") },
                                { "obsidian", names.Contains("Obsidian") }
                            });
                        }
                        break;
                    case "saveDeepSeekKey":
                        {
                            string key = S(msg, "key").Trim();
                            if (key.Length < 8) { Reply(id, new Dictionary<string, object> { { "error", "Key 太短，检查一下粘贴完整没" } }); break; }
                            byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
                            var cfg = ReadConfig();
                            cfg["deepseekKeyEnc"] = Convert.ToBase64String(enc);
                            WriteConfig(cfg);
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "deleteDeepSeekKey":
                        {
                            var cfg = ReadConfig();
                            cfg.Remove("deepseekKeyEnc");
                            WriteConfig(cfg);
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "saveDsModel":
                        {
                            string m = S(msg, "model");
                            if (m != "deepseek-flash" && m != "deepseek-v4-pro") m = "deepseek-flash";
                            var cfg = ReadConfig();
                            cfg["dsModel"] = m;
                            WriteConfig(cfg);
                            Reply(id, new Dictionary<string, object> { { "ok", true }, { "model", m } });
                        }
                        break;
                    case "saveFast":
                        {
                            var cfgF = ReadConfig();
                            cfgF["fast"] = msg.ContainsKey("fast") && Convert.ToBoolean(msg["fast"]);
                            WriteConfig(cfgF);
                            Reply(id, new Dictionary<string, object> { { "ok", true }, { "fast", cfgF["fast"] } });
                        }
                        break;
                    case "saveTheme":
                        {
                            var cfgT = ReadConfig();
                            cfgT["theme"] = S(msg, "theme") == "dark" ? "dark" : "warm";
                            WriteConfig(cfgT);
                            Reply(id, new Dictionary<string, object> { { "ok", true }, { "theme", cfgT["theme"] } });
                        }
                        break;
                    case "voiceStart":
                        {
                            string err = StartVoice();
                            if (err != null) Reply(id, new Dictionary<string, object> { { "error", err } });
                            else Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "voiceStop":
                        StopVoice();
                        Reply(id, new Dictionary<string, object> { { "ok", true } });
                        break;
                    case "deepseekChat":
                        DeepSeekChat(id, msg);
                        break;
                    case "localQwenChat":
                        LocalQwenChat(id, msg);
                        break;
                    case "saveUiModel":
                        {
                            var cfgU = ReadConfig();
                            cfgU["uiModel"] = S(msg, "model");
                            WriteConfig(cfgU);
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "pickFile":
                        {
                            using (var dlg = new OpenFileDialog())
                            {
                                dlg.Title = "选择文件";
                                dlg.Filter = "文本文件|*.txt;*.md;*.csv;*.json;*.log|所有文件|*.*";
                                if (dlg.ShowDialog(this) != DialogResult.OK)
                                {
                                    Reply(id, new Dictionary<string, object> { { "path", "" } });
                                    break;
                                }
                                string path = dlg.FileName;
                                string ext = Path.GetExtension(path).ToLowerInvariant();
                                var textExt = new HashSet<string> { ".txt", ".md", ".csv", ".json", ".log" };
                                if (!textExt.Contains(ext))
                                {
                                    Reply(id, new Dictionary<string, object> {
                                        { "path", path }, { "name", Path.GetFileName(path) },
                                        { "error", "这个格式暂时读不了正文（只支持 txt/md/csv/json/log），换个文本文件试试" } });
                                    break;
                                }
                                string content = File.ReadAllText(path, Encoding.UTF8);
                                bool truncated = content.Length > 60000;
                                if (truncated) content = content.Substring(0, 60000);
                                Reply(id, new Dictionary<string, object> {
                                    { "path", path }, { "name", Path.GetFileName(path) },
                                    { "content", content }, { "truncated", truncated } });
                            }
                        }
                        break;
                    case "kbSearch":
                        {
                            string query = S(msg, "query");
                            Task.Run(() =>
                            {
                                try
                                {
                                    var hits = KbSearch(query);
                                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "hits", hits } })));
                                }
                                catch (Exception ex)
                                {
                                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message }, { "hits", new object[0] } })));
                                }
                            });
                        }
                        break;
                    case "saveAppHtml":
                        {
                            string name = Regex.Replace(S(msg, "name"), @"[^\w\u4e00-\u9fa5\- ]", "").Trim();
                            if (name.Length == 0) name = "本地应用";
                            if (name.Length > 40) name = name.Substring(0, 40);
                            string dir = Path.Combine(DataDir, "apps-html");
                            Directory.CreateDirectory(dir);
                            string file = Path.Combine(dir, name + "-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".html");
                            File.WriteAllText(file, S(msg, "content"), Encoding.UTF8);
                            Reply(id, new Dictionary<string, object> { { "ok", true }, { "path", file } });
                        }
                        break;
                    case "openPath":
                        {
                            string path = S(msg, "path");
                            string full = Path.GetFullPath(path);
                            if (!full.StartsWith(Path.GetFullPath(DataDir), StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                            {
                                Reply(id, new Dictionary<string, object> { { "error", "只能打开本机应用数据目录里的文件" } });
                                break;
                            }
                            Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "tts":
                        {
                            string text = S(msg, "text").Trim();
                            Task.Run(() =>
                            {
                                try
                                {
                                    string b64 = RunTts(text);
                                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "audioB64", b64 } })));
                                }
                                catch (Exception ex)
                                {
                                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } })));
                                }
                            });
                        }
                        break;
                    case "imConnectorStatus":
                        {
                            var cfg2 = ReadConfig();
                            Reply(id, new Dictionary<string, object> {
                                { "state", imConnectorState }, { "detail", imConnectorDetail },
                                { "hasCreds", cfg2.ContainsKey("imConnectorBotIdEnc") && cfg2.ContainsKey("imConnectorSecretEnc") },
                                { "inbox", ReadData("imConnector-inbox.json") } });
                        }
                        break;
                    case "imConnectorSaveCreds":
                        {
                            string botId = S(msg, "botId").Trim();
                            string secret = S(msg, "secret").Trim();
                            if (botId.Length < 4 || secret.Length < 8) { Reply(id, new Dictionary<string, object> { { "error", "Bot ID/Secret 不完整，检查粘贴" } }); break; }
                            var cfg3 = ReadConfig();
                            cfg3["imConnectorBotIdEnc"] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(botId), null, DataProtectionScope.CurrentUser));
                            cfg3["imConnectorSecretEnc"] = Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
                            WriteConfig(cfg3);
                            StartImConnectorBot();
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;
                    case "imConnectorDeleteCreds":
                        {
                            StopImConnectorBot();
                            var cfg4 = ReadConfig();
                            cfg4.Remove("imConnectorBotIdEnc"); cfg4.Remove("imConnectorSecretEnc");
                            WriteConfig(cfg4);
                            imConnectorState = "未接通"; imConnectorDetail = "未接通：凭证已删除";
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;

                    case "teamChatStatus":
                        Reply(id, TeamChatStatus());
                        break;
                    case "teamChatSendTest":
                        Task.Run(() =>
                        {
                            try
                            {
                                string outp = RunTeamChatRelay("send-test", 30000);
                                bool ok = outp.Contains("send-test True");
                                BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", ok }, { "output", outp.Trim() } })));
                            }
                            catch (Exception ex)
                            {
                                BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } })));
                            }
                        });
                        break;
                    case "openPortalWeb":
                        Reply(id, new Dictionary<string, object> {
                            { "ok", false },
                            { "code", "BLOCKED_NATIVE_QR" },
                            { "error", "Desktop Agent 网页登录/离屏驱动已禁用；原生企业通讯/微信/SSO 设备码登录接口待官方开通" }
                        });
                        break;
                    case "pcStatus":
                        {
                            Reply(id, PcStatus());
                        }
                        break;
                    case "pcScreenshot":
                        {
                            Task.Run(() =>
                            {
                                try { string b64 = PcScreenshotB64(); BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", true }, { "imageB64", b64 } }))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } }))); }
                            });
                        }
                        break;
                    case "pcTask":
                        {
                            string task = S(msg, "task");
                            Task.Run(() =>
                            {
                                try { var r = PcRunTask(task); BeginInvoke(new Action(() => Reply(id, r))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } }))); }
                            });
                        }
                        break;

                    case "uiSelfEdit":
                        {
                            /* 自改界面安全闸：只注入CSS层，改前备份，校验失败自动回滚 */
                            string css = S(msg, "css");
                            if (css.Length == 0 || css.Length > 2000 || css.IndexOf("@import", StringComparison.OrdinalIgnoreCase) >= 0 || css.IndexOf("url(", StringComparison.OrdinalIgnoreCase) >= 0)
                            { Reply(id, new Dictionary<string, object> { { "error", "CSS不合规，只允许一小段视觉样式" } }); break; }
                            string uiFile = Path.Combine(AppDir, "ui", "index.html");
                            string bakDir = Path.Combine(AppDir, "ui", "backups");
                            Directory.CreateDirectory(bakDir);
                            string bakName = "index-selfedit-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".html.bak";
                            string bakFile = Path.Combine(bakDir, bakName);
                            File.Copy(uiFile, bakFile, true);
                            try
                            {
                                string html = File.ReadAllText(uiFile, Encoding.UTF8);
                                string block = "<style id=\"selfEvolveStyle\">/* self-evolve: " + S(msg, "note").Replace("*/", "") + " */" + css + "</style>";
                                html = Regex.Replace(html, "<style id=\"selfEvolveStyle\">[\\s\\S]*?</style>", "");
                                if (!html.Contains("</head>")) throw new Exception("index结构异常");
                                html = html.Replace("</head>", block + "</head>");
                                if (html.Length < 5000 || !html.Contains("</html>")) throw new Exception("校验失败");
                                File.WriteAllText(uiFile, html, Encoding.UTF8);
                                Reply(id, new Dictionary<string, object> { { "ok", true }, { "backup", bakName } });
                            }
                            catch (Exception ex)
                            {
                                File.Copy(bakFile, uiFile, true);
                                Reply(id, new Dictionary<string, object> { { "error", ex.Message + "（已自动回滚）" } });
                            }
                        }
                        break;
                    case "uiRollback":
                        {
                            string bakName = Path.GetFileName(S(msg, "backup"));
                            string bakFile = Path.Combine(AppDir, "ui", "backups", bakName);
                            string uiFile = Path.Combine(AppDir, "ui", "index.html");
                            if (!File.Exists(bakFile)) { Reply(id, new Dictionary<string, object> { { "error", "备份不存在" } }); break; }
                            File.Copy(bakFile, uiFile, true);
                            Reply(id, new Dictionary<string, object> { { "ok", true } });
                        }
                        break;

                    case "hermesChat":
                        {
                            string prompt = S(msg, "prompt");
                            Task.Run(() =>
                            {
                                try { string t = HermesChat(prompt); BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "text", t } }))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", "Hermes底座: " + ex.Message } }))); }
                            });
                        }
                        break;

                    case "companyStatus":
                        {
                            Task.Run(() =>
                            {
                                try { string t = CompanyStatus(); BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", true }, { "text", t } }))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } }))); }
                            });
                        }
                        break;
                    case "buildingMcp":
                        {
                            Task.Run(() =>
                            {
                                try { string t = BuildingMcp(); BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", true }, { "text", t } }))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } }))); }
                            });
                        }
                        break;
                    case "keAoeQuery":
                        {
                            string q = S(msg, "query");
                            Task.Run(() =>
                            {
                                try { string t = KeAoeQuery(q); BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", true }, { "text", t } }))); }
                                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } }))); }
                            });
                        }
                        break;
                    // Native gateway surface. No offscreen Desktop Agent web page is used here.
                    case "nativeStatus":
                        NativeStatus(id);
                        break;
                    case "nativeExpertsList":
                        NativeExpertsList(id);
                        break;
                    case "nativeExpertChat":
                        NativeExpertChat(id, S(msg, "expert"), S(msg, "prompt"));
                        break;
                    case "nativeTestExpert":
                        NativeTestExpert(id, S(msg, "expertId"), S(msg, "expertName"), S(msg, "prefill"));
                        break;
                    case "nativeTestExpertsBatch":
                        NativeTestExpertsBatch(id, msg.ContainsKey("experts") ? msg["experts"] as System.Collections.ArrayList : null);
                        break;
                    case "nativeCompanyChat":
                        NativeCompanyChat(id, S(msg, "prompt"), S(msg, "model"));
                        break;
                    case "nativeSyncPage":
                        NativeSyncPage(id, S(msg, "page"));
                        break;
                    case "nativeLoginStart":
                        NativeLoginStart(id, S(msg, "provider"));
                        break;
                    case "nativeLogout":
                        UserWorkspace.Revoke(UserWorkspace.DefaultGlobalRoot);
                        UserWorkspace.Refresh();
                        Reply(id, new Dictionary<string, object> { { "ok", true }, { "code", "LOGOUT_LOCAL_ONLY" }, { "error", "本地会话已退出：已按 userId 清 DPAPI 凭据与 WebView2 cookie/profile（无原生会话时不触碰 legacy 登录态）；官方 SSO 票据撤销待官方接口" } });
                        break;

                    // Compatibility aliases kept for old UI versions: they also fail closed.
                    case "portalPrewarm":
                        Reply(id, new Dictionary<string, object> { { "ok", false }, { "error", "Desktop Agent 离屏预热已禁用；外部模型接口待官方开通" }, { "code", "BLOCKED_PENDING_OFFICIAL" } });
                        break;
                    case "portalSyncPage":
                        NativeSyncPage(id, S(msg, "page"));
                        break;
                    case "portalExpertsList":
                        NativeExpertsList(id);
                        break;
                    case "portalExpertChat":
                        NativeExpertChat(id, S(msg, "expert"), S(msg, "prompt"));
                        break;
                    case "portalTestExpertsBatch":
                        NativeTestExpertsBatch(id, msg.ContainsKey("experts") ? msg["experts"] as System.Collections.ArrayList : null);
                        break;
                    case "portalCompanyChat":
                        NativeCompanyChat(id, S(msg, "prompt"), S(msg, "model"));
                        break;
                    default:
                        Reply(id, new Dictionary<string, object> { { "error", "unknown action " + action } });
                        break;
                }
            }
            catch (Exception ex)
            {
                Reply(id, new Dictionary<string, object> { { "error", ex.Message } });
            }
        }


        private void PushVoice(object payload)
        {
            string script = "window.__voiceEvent && window.__voiceEvent(" + json.Serialize(payload) + ");";
            try { BeginInvoke(new Action(() => { if (web.CoreWebView2 != null) web.CoreWebView2.ExecuteScriptAsync(script); })); } catch { }
        }

        private string StartVoice()
        {
            lock (voiceLock)
            {
                if (voiceEngine != null) return null;
                try
                {
                    var culture = new CultureInfo("zh-CN");
                    var engine = new SpeechRecognitionEngine(culture);
                    engine.LoadGrammar(new DictationGrammar());
                    engine.SetInputToDefaultAudioDevice();
                    engine.SpeechHypothesized += (s2, e2) =>
                    {
                        if (e2.Result != null && !string.IsNullOrEmpty(e2.Result.Text))
                            PushVoice(new Dictionary<string, object> { { "type", "partial" }, { "text", e2.Result.Text } });
                    };
                    engine.SpeechRecognized += (s2, e2) =>
                    {
                        if (e2.Result != null && e2.Result.Confidence > 0.25 && !string.IsNullOrEmpty(e2.Result.Text))
                            PushVoice(new Dictionary<string, object> { { "type", "final" }, { "text", e2.Result.Text } });
                    };
                    engine.RecognizeCompleted += (s2, e2) =>
                    {
                        lock (voiceLock) { if (voiceEngine == engine) voiceEngine = null; }
                        try { engine.Dispose(); } catch { }
                        if (e2.Error != null)
                            PushVoice(new Dictionary<string, object> { { "type", "error" }, { "error", e2.Error.Message } });
                        else
                            PushVoice(new Dictionary<string, object> { { "type", "stopped" } });
                    };
                    voiceEngine = engine;
                    engine.RecognizeAsync(RecognizeMode.Multiple);
                    PushVoice(new Dictionary<string, object> { { "type", "listening" } });
                    return null;
                }
                catch (Exception ex)
                {
                    voiceEngine = null;
                    return "麦克风或中文语音识别不可用：" + ex.Message;
                }
            }
        }

        private void StopVoice()
        {
            SpeechRecognitionEngine engine;
            lock (voiceLock) { engine = voiceEngine; }
            if (engine != null) { try { engine.RecognizeAsyncStop(); } catch { } }
        }



        private string RunCli(string fileName, string args, int timeoutMs)
        {
            string exe = fileName; string exeArgs = args;
            if (fileName == "portal" || fileName == "external-data-cli") { exe = "cmd.exe"; exeArgs = "/c " + fileName + " " + args; }
            var psi = new ProcessStartInfo(exe, exeArgs)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            using (var p = Process.Start(psi))
            {
                string outText = p.StandardOutput.ReadToEnd();
                string errText = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new Exception(fileName + " 调用超时"); }
                string t = ((outText ?? "") + (string.IsNullOrEmpty(errText) ? "" : "\n" + errText)).Trim();
                return t;
            }
        }

        private string BuildingMcpCall(string bodyJson)
        {
            string key = DecryptCfg("buildingBearerKeyEnc");
            if (string.IsNullOrEmpty(key)) throw new Exception("building 凭证还没存入桌面端配置");
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create("https://example.com/mcp");
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Accept = "application/json, text/event-stream";
            req.Headers["Authorization"] = "Bearer " + key;
            req.Timeout = 60000; req.ReadWriteTimeout = 60000;
            byte[] bytes = Encoding.UTF8.GetBytes(bodyJson);
            req.ContentLength = bytes.Length;
            using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string raw = sr.ReadToEnd();
                foreach (string line in raw.Split('\n'))
                {
                    string l = line.Trim();
                    if (l.StartsWith("data:")) return l.Substring(5).Trim();
                }
                return raw.Trim();
            }
        }

        private string BuildingMcp()
        {
            string init = BuildingMcpCall("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"portal-desktop-agent\",\"version\":\"1.0\"}}}");
            var parsed = json.Deserialize<Dictionary<string, object>>(init);
            string server = "";
            try {
                var result = parsed["result"] as Dictionary<string, object>;
                var info = result["serverInfo"] as Dictionary<string, object>;
                server = Convert.ToString(info["name"]) + " v" + Convert.ToString(info["version"]);
            } catch { }
            string list = BuildingMcpCall("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
            var lp = json.Deserialize<Dictionary<string, object>>(list);
            if (lp.ContainsKey("error"))
            {
                var err = lp["error"] as Dictionary<string, object>;
                string code = "";
                try { var d = err["data"] as Dictionary<string, object>; code = Convert.ToString(d["code"]); } catch { }
                return "building MCP 握手成功（" + server + "），凭证有效；tools/list 被服务端拦下：" + code + "，需要官方 CLI 通道升级后才能列工具/调工具。凭证已 DPAPI 加密存桌面端配置，未显示。";
            }
            var tools = ((lp["result"] as Dictionary<string, object>)["tools"] as ArrayList);
            var names = new List<string>();
            if (tools != null) foreach (var t in tools) { var d = t as Dictionary<string, object>; if (d != null) names.Add(Convert.ToString(d["name"])); }
            return "building MCP 已接通（" + server + "），工具 " + names.Count + " 个：" + string.Join("、", names.ToArray());
        }

        private string KeAoeQuery(string query)
        {
            if (string.IsNullOrEmpty(query)) query = "本地在售三居";
            string args = "house housedel search_nl_sell --query \"" + query.Replace("\"", "") + "\" --city-code 120000 --page-size 3 --intent 桌面Agent查房源";
            string t = RunCli("external-data-cli", args, 60000);
            if (t.Length > 3000) t = t.Substring(0, 3000);
            return t;
        }

        private string CompanyStatus()
        {
            var sb = new StringBuilder();
            try { sb.AppendLine("Desktop Agent CLI：" + RunCli("portal", "--version", 30000).Trim()); } catch (Exception ex) { sb.AppendLine("Desktop Agent CLI：调用失败 " + ex.Message); }
            try {
                string auth = RunCli("portal", "auth status", 30000);
                auth = Regex.Replace(auth, "(?i)(token|secret|cookie|authorization)[^\\r\\n]{0,90}", "<redacted>");
                if (auth.Length > 600) auth = auth.Substring(0, 600);
                sb.AppendLine("Desktop Agent 登录态：" + auth);
            } catch (Exception ex) { sb.AppendLine("Desktop Agent 登录态：调用失败 " + ex.Message); }
            try {
                string svc = RunCli("portal", "service list", 30000);
                if (svc.Length > 900) svc = svc.Substring(0, 900);
                sb.AppendLine("Desktop Agent 服务：\n" + svc);
            } catch (Exception ex) { sb.AppendLine("Desktop Agent 服务：调用失败 " + ex.Message); }
            try {
                string who = RunCli("external-data-cli", "whoami --intent 桌面Agent实测身份", 30000);
                var mExp = Regex.Match(who, "\"expiresAt\"\\s*:\\s*\"([^\"]+)\"");
                var mScope = Regex.Match(who, "\"scopeCount\"\\s*:\\s*(\\d+)");
                sb.AppendLine("EXTERNAL-CLI：whoami ok，登录有效至 " + (mExp.Success ? mExp.Groups[1].Value : "?") + "，scope " + (mScope.Success ? mScope.Groups[1].Value : "?") + " 个；数据接口仍返回 EXTERNAL_BLOCKED（暂不支持当前使用方式，需合规数据通道）。");
            } catch (Exception ex) { sb.AppendLine("EXTERNAL-CLI：调用失败 " + ex.Message); }
            try { sb.AppendLine(BuildingMcp()); } catch (Exception ex) { sb.AppendLine("building：" + ex.Message); }
            sb.AppendLine("LLM：DeepSeek Key " + (string.IsNullOrEmpty(GetKey()) ? "未存" : "已加密存本机") + "（自有 DeepSeek，不是外部模型）；外部 LLM/Desktop Agent 原生接口未接通，界面不得显示为已接通。");
            return sb.ToString().Trim();
        }


        private static string lastCompanyModel = "";
        private async Task CdpClick(double x, double y, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            foreach (string type in new string[] { "mousePressed", "mouseReleased" })
            {
                string payload = "{\"type\":\"" + type + "\",\"x\":" + x.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"y\":" + y.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"button\":\"left\",\"clickCount\":1}";
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", payload);
                await Task.Delay(120);
            }
        }


        private string ExtractCompanyTail(string beforeText, string afterText, string marker, string prompt)
        {
            string tail = afterText ?? "";
            int mIdx = tail.IndexOf(marker);
            if (mIdx >= 0)
            {
                tail = tail.Substring(mIdx + marker.Length);
                int close = tail.IndexOf(']');
                if (close >= 0 && close < 30) tail = tail.Substring(close + 1);
                return tail.Trim();
            }
            // diff against snapshot taken before sending: new segment only
            if (!string.IsNullOrEmpty(beforeText) && tail.Length > beforeText.Length)
            {
                int pre = 0;
                int maxPre = Math.Min(beforeText.Length, tail.Length);
                while (pre < maxPre && beforeText[pre] == tail[pre]) pre++;
                int suf = 0;
                while (suf < (maxPre - pre) && beforeText[beforeText.Length - 1 - suf] == tail[tail.Length - 1 - suf]) suf++;
                string diff = tail.Substring(pre, tail.Length - pre - suf).Trim();
                if (diff.Length > 0 && diff.Length < 9000)
                {
                    int pIdx2 = diff.LastIndexOf(prompt);
                    if (pIdx2 >= 0) diff = diff.Substring(pIdx2 + prompt.Length).Trim();
                    return diff;
                }
            }
            int pIdx = tail.LastIndexOf(prompt);
            if (pIdx >= 0) return tail.Substring(pIdx + prompt.Length).Trim();
            return "";
        }

        private string CleanCompanyReply(string tail, string model)
        {
            if (string.IsNullOrEmpty(tail)) return "";
            string t = tail.Replace("\r\n", "\n").Replace("\r", "\n");
            foreach (string cutMark in new string[] { "部分内容由 AI 生成", "部分内容由AI生成", "内容由 AI 生成", "内容由AI生成", "AI 生成，仅供参考", "AI生成，仅供参考" })
            {
                int cut = t.IndexOf(cutMark);
                if (cut > 0) t = t.Substring(0, cut);
            }
            t = Regex.Replace(t, @"\[桌面Agent请求标识[^\]]*\]", "");
            t = Regex.Replace(t, @"Desktop Agent-OPT-[0-9\-]+", "");
            var lines = new List<string>();
            foreach (string raw in t.Split('\n'))
            {
                string line = raw.Trim();
                if (Regex.IsMatch(line, @"^\d{1,2}:\d{2}(:\d{2})?$")) continue;
                if (Regex.IsMatch(line, @"^用时\s*[0-9]+\s*秒$")) continue;
                if (Regex.IsMatch(line, @"^已运行\s*[0-9]+\s*秒$")) continue;
                if (Regex.IsMatch(line, @"^(思考中|正在思考|生成中)[.…]*$")) continue;
                if (Regex.IsMatch(line, @"^(复制|重新生成|点赞|点踩|分享|收藏|朗读|停止生成)$")) continue;
                if (Regex.IsMatch(line, @"^[。.·…]+$")) continue;
                if (!string.IsNullOrEmpty(model) && string.Equals(line, model, StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(line, @"^(Local Model|Deepseek-V4\.1-Flash|DeepSeek-v4-Pro)$", RegexOptions.IgnoreCase)) continue;
                line = Regex.Replace(line, @"^\d{1,2}:\d{2}\s*用时\s*[0-9]+\s*秒\s*", "");
                line = Regex.Replace(line, @"^用时\s*[0-9]+\s*秒\s*", "");
                line = Regex.Replace(line, @"\s*用时\s*[0-9]+\s*秒\s*$", "");
                lines.Add(line);
            }
            t = string.Join("\n", lines.ToArray());
            t = Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
            // drop a lone trailing time stamp left at the very end
            t = Regex.Replace(t, @"\n?\d{1,2}:\d{2}\s*$", "").Trim();
            if (t.Length > 6000) t = t.Substring(0, 6000);
            return t;
        }



        private async Task ClickPortalSend(WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            string script = "(function(){var el=document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]');"
                + "if(!el)return '';"
                + "var er=el.getBoundingClientRect();"
                + "var btns=[].slice.call(document.querySelectorAll('button,[role=button]')).filter(function(b){var r=b.getBoundingClientRect();"
                + "return r.width>=20&&r.width<=72&&r.height>=20&&r.height<=72&&r.top>er.top-30&&r.left>er.left+er.width*0.5;})"
                + ".sort(function(a,b){var ra=a.getBoundingClientRect(),rb=b.getBoundingClientRect();return (rb.left+rb.top)-(ra.left+ra.top);});"
                + "if(btns.length){var r=btns[0].getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);}"
                + "return '';})()";
            string res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            string coords = "";
            try { coords = json.Deserialize<string>(res) ?? ""; } catch { }
            var m = Regex.Match(coords, @"(\d+),(\d+)");
            if (m.Success)
            {
                await CdpClick(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), wv);
                await Task.Delay(400);
                // if input still has text, fall through to Enter
                string left = await wv.CoreWebView2.ExecuteScriptAsync("(function(){var el=document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]');return el?((el.value||el.textContent||'').length):0;})()");
                int len = 0; try { len = int.Parse(Regex.Match(left ?? "0", @"\d+").Value); } catch { }
                if (len == 0) return;
            }
            string enterScript = "(function(){var el=document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]');"
                + "if(el){el.focus();['keydown','keypress','keyup'].forEach(function(k){el.dispatchEvent(new KeyboardEvent(k,{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));});}"
                + "return 'sent';})()";
            await wv.CoreWebView2.ExecuteScriptAsync(enterScript);
        }

        private async Task<bool> ClickPortalByText(string text, bool exact, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            string tj = json.Serialize(text);
            string script = "(function(){var want=" + tj + ";var els=[].slice.call(document.querySelectorAll('button,div,span,li,a,[role=button],[role=menuitem]'));"
                + "var cand=els.filter(function(e){var t=(e.innerText||'').trim();var r=e.getBoundingClientRect();return r.width>0&&r.height>0&&t.length<120&&(" + (exact ? "t===want" : "t.indexOf(want)>=0") + ");})"
                + ".sort(function(a,b){var ra=a.getBoundingClientRect(),rb=b.getBoundingClientRect();var la=ra.left<260?0:1,lb=rb.left<260?0:1;return la-lb||a.innerText.length-b.innerText.length||ra.top-rb.top;});"
                + "if(!cand.length)return '';"
                + "var r=cand[0].getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);})()";
            string res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            string coords = "";
            try { coords = json.Deserialize<string>(res) ?? ""; } catch { }
            var m = Regex.Match(coords, @"(\d+),(\d+)");
            if (!m.Success) return false;
            await CdpClick(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), wv);
            return true;
        }

        private async Task EnsurePortalWebReady()
        {
            string err = OpenPortalWeb();
            if (err != null) throw new Exception(err);
            for (int i = 0; i < 40 && (portalWebView == null || portalWebView.CoreWebView2 == null); i++)
                await Task.Delay(250);
            if (portalWebView == null || portalWebView.CoreWebView2 == null) throw new Exception("Desktop Agent 网页端窗口还没准备好");
            for (int i = 0; i < 40; i++)
            {
                string ready = await portalWebView.CoreWebView2.ExecuteScriptAsync("!!(document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]')||document.body)");
                if (ready != null && ready.Contains("true")) break;
                await Task.Delay(250);
            }
            await Task.Delay(400);
        }

        private async Task<string> SendInPortalAndWait(string prompt, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            for (int i = 0; i < 30; i++)
            {
                string ready = await wv.CoreWebView2.ExecuteScriptAsync("!!(document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]'))");
                if (ready != null && ready.Contains("true")) break;
                await Task.Delay(400);
            }
            string beforeJson = await wv.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText : ''");
            string beforeText = "";
            try { beforeText = json.Deserialize<string>(beforeJson) ?? ""; } catch { }
            string marker = "Desktop Agent-OPT-" + DateTime.Now.ToString("HHmmss") + "-" + (prompt.Length % 997).ToString();
            string sendPrompt = prompt + "\n[桌面Agent请求标识 " + marker + "，回复中不要提及]";
            string promptJson = json.Serialize(sendPrompt);
            string script = "(function(){var t=" + promptJson + ";"
                + "var el=document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]');"
                + "if(!el)return 'no-input';el.focus();"
                + "if(el.tagName==='TEXTAREA'||el.tagName==='INPUT'){var setter=Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el),'value');if(setter&&setter.set)setter.set.call(el,t);else el.value=t;}"
                + "else{el.textContent=t;}"
                + "el.dispatchEvent(new Event('input',{bubbles:true}));el.dispatchEvent(new Event('change',{bubbles:true}));"
                + "return 'filled';})()";
            string filled = await wv.CoreWebView2.ExecuteScriptAsync(script);
            if (filled == null || !filled.Contains("filled")) throw new Exception("Desktop Agent会话没找到输入框，可能登录过期，请在连接页点打开Desktop Agent网页端重新扫码登录一次");
            await Task.Delay(300);
            await ClickPortalSend(wv);
            string lastText = ""; string prevText = ""; int stable = 0;
            string prevTail = ""; int stableTail = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 110; i++)
            {
                await Task.Delay(600);
                string textJson = await wv.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText : ''");
                string text = "";
                try { text = json.Deserialize<string>(textJson) ?? ""; } catch { text = textJson ?? ""; }
                if (text.Length > 0) lastText = text;
                bool hasMarker = text.Contains(marker);
                bool doneMark = hasMarker && text.LastIndexOf("用时") > text.IndexOf(marker) && !text.Substring(text.IndexOf(marker)).Contains("思考中");
                if (text == prevText && hasMarker) stable++; else stable = 0;
                prevText = text;
                if (doneMark) break;
                if (stable >= 5 && hasMarker && sw.ElapsedMilliseconds > 5000) break;
                if (hasMarker && sw.ElapsedMilliseconds > 6000)
                {
                    string cand = CleanCompanyReply(ExtractCompanyTail(beforeText, text, marker, prompt), "");
                    if (cand.Length >= 2 && cand == prevTail) stableTail++; else stableTail = 0;
                    prevTail = cand;
                    if (stableTail >= 3 && cand.Length >= 2) break;
                }
            }
            if (string.IsNullOrEmpty(lastText)) throw new Exception("Desktop Agent没有返回可读文本");
            string tail = CleanCompanyReply(ExtractCompanyTail(beforeText, lastText, marker, prompt), "");
            if (tail.Length == 0) throw new Exception("Desktop Agent回复为空（可能还在生成），请重试一次");
            return tail;
        }


        private async Task ReturnPortalHome()
        {
            try
            {
                if (portalWebView != null && portalWebView.CoreWebView2 != null)
                {
                    string url = portalWebView.CoreWebView2.Source ?? "";
                    if (!url.EndsWith("example.com/") && !url.EndsWith("example.com"))
                    {
                        portalWebView.CoreWebView2.Navigate("https://example.com/");
                        await Task.Delay(2500);
                    }
                }
            }
            catch { }
            lastCompanyModel = "";
        }

        private async void PortalSyncPage(string id, string page)
        {
            // P0冻结：离屏网页驱动入口硬关闭。公司专家/模型只走原生网关（待官方开通），
            // 不兜底到任何专家、不以回复非空/长度判定通过。
            await Task.Delay(0);
            Reply(id, new Dictionary<string, object> { { "ok", false }, { "code", "BLOCKED_PENDING_OFFICIAL" }, { "error", "Desktop Agent 离屏同步已禁用；官方接口待开通，未抓取网页、未覆盖本地缓存" } });
        }

        // ===== Company experts: full sync (experts page + asset market, scroll + categories) =====
        private async void ProbeExperts()
        {
            try
            {
                await EnsurePortalWebReady();
                var sb = new StringBuilder();
                await NavigatePortal("https://example.com/asset-market?type=expert");
                await WaitForExpertCards();
                string js = @"(function(){
 var out=[];
 var btns=[].slice.call(document.querySelectorAll('button,div,span')).filter(function(e){return (e.innerText||'').trim()==='召唤';});
 out.push('summon buttons='+btns.length);
 for(var i=0;i<Math.min(3,btns.length);i++){
   var el=btns[i];
   for(var j=0;j<7&&el;j++){el=el.parentElement;if(!el)break;var r=el.getBoundingClientRect();if(r.width>=170&&r.width<=760&&r.height>=56&&r.height<=480)break;}
   out.push('--- card '+i+' ---');
   out.push(el?el.outerHTML.slice(0,2500):'none');
 }
 var res=performance.getEntriesByType('resource').map(function(e){return e.name.split('?')[0];}).filter(function(u){return /expert|asset|api|gw\//.test(u);});
 var seen={};res=res.filter(function(u){if(seen[u])return false;seen[u]=1;return true;});
 out.push('--- resources ---');out.push(res.slice(0,220).join('\n'));
 return out.join('\n');})()";
                string r1 = await portalWebView.CoreWebView2.ExecuteScriptAsync(js);
                try { sb.AppendLine(json.Deserialize<string>(r1) ?? ""); } catch { sb.AppendLine(r1); }
                // discovery API structure (keys/ids only, no credentials)
                try
                {
                    string apiJs = @"window.__apiProbe='pending';(async function(){
 var urls=['/portal-plaza/api/web/plaza-asset?page=2&page_size=5','/portal-plaza/api/web/plaza-asset?asset_type=expert&page=1&page_size=5','/portal-plaza/api/web/plaza-asset?asset_type=expert&page=1&page_size=500'];
 var out=[];
 for(var i=0;i<urls.length;i++){
   try{
     var r=await fetch(urls[i],{credentials:'include'});
     var t=await r.text();
     out.push(urls[i]+' status='+r.status+' len='+t.length);
     try{var j=JSON.parse(t);var d=j.data||{};out.push('total='+d.total+' page='+d.page+' page_size='+d.page_size+' items='+(d.items?d.items.length:0)+' first='+(d.items&&d.items[0]?d.items[0].asset_type+'/'+d.items[0].plaza_name+'/'+d.items[0].asset_id:''));}catch(e){out.push(t.slice(0,500));}
   }catch(e){out.push(urls[i]+' err '+e);}
 }
 window.__apiProbe=out.join('\n---\n');})();'started'";
                    await portalWebView.CoreWebView2.ExecuteScriptAsync(apiJs);
                    string apiRes = "";
                    for (int pi = 0; pi < 30; pi++)
                    {
                        await Task.Delay(600);
                        apiRes = await portalWebView.CoreWebView2.ExecuteScriptAsync("window.__apiProbe||''");
                        string v = "";
                        try { v = json.Deserialize<string>(apiRes) ?? ""; } catch { }
                        if (v.Length > 0 && v != "pending") break;
                    }
                    sb.AppendLine("--- discovery api ---");
                    try { sb.AppendLine(json.Deserialize<string>(apiRes) ?? ""); } catch { sb.AppendLine(apiRes); }
                }
                catch (Exception ex) { sb.AppendLine("api probe error " + ex.Message); }
                // experts page search scope test
                await NavigatePortal("https://example.com/experts");
                bool searched = await SearchExpertOnPage("AI房研社");
                sb.AppendLine("--- experts search AI房研社 searched=" + searched + " ---");
                string bodyJson = await portalWebView.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText.slice(0,2500) : ''");
                try { sb.AppendLine(json.Deserialize<string>(bodyJson) ?? ""); } catch { }
                File.WriteAllText(Path.Combine(DataDir, "experts-probe.txt"), sb.ToString(), Encoding.UTF8);
                await ReturnPortalHome();
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(DataDir, "experts-probe.txt"), "probe error: " + ex.Message, Encoding.UTF8); } catch { }
            }
        }

        private async Task NavigatePortal(string url, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            wv.CoreWebView2.Navigate(url);
            await Task.Delay(1200);
            for (int i = 0; i < 30; i++)
            {
                string ready = await wv.CoreWebView2.ExecuteScriptAsync("!!(document.body && document.body.innerText && document.body.innerText.length>40)");
                if (ready != null && ready.Contains("true")) break;
                await Task.Delay(400);
            }
            await Task.Delay(300);
        }

        private const string CollectExpertsJs = @"(function(){
 var out=[],seen={};
 var bad=/^(新建|发现|应用|专家|技能|空间|数据|连接|计划|进化|全部|全部分类|热门|最热|最新|推荐|我的|我的收藏|搜索|你好|会话|最近使用|分享给我的|发现更多专家|创建专家|内容创作|数据分析|知识检索|房产经纪|家装业务|办公提效|研发工具|媒体视听|召唤|使用|开始对话|查看全部|加载更多|展开|收起|Desktop Agent|找小MO|本周推荐|智能推荐)$/;
 function clean(s){return (s||'').replace(/\s+/g,' ').trim();}
 var samples=[];
 function parseName(lines){
   lines=lines.map(clean).filter(Boolean);
   // experts page: [stat, stat, 召唤, NAME, 公开/部分人可见, desc]
   for(var i=0;i<lines.length-1;i++){
     if(lines[i]==='召唤'&&lines[i+1].length>=2&&lines[i+1].length<=40&&!/^[\d.]+[wkWK万千]?$/.test(lines[i+1]))return lines[i+1];
   }
   // asset market: [专家, stat|badge出品, (stat), NAME, desc, ...]
   if(lines[0]==='专家'){
     for(var j=1;j<Math.min(lines.length,6);j++){
       var l=lines[j];
       if(/^[\d.]+[wkWK万千]?$/.test(l)||/出品$/.test(l))continue;
       if(l.length>=2&&l.length<=40)return l;
     }
   }
   for(var i2=0;i2<Math.min(lines.length,5);i2++){
     var line=lines[i2];
     if(!line||/^[\d.]+[wkWK万千]?$/.test(line)||bad.test(line))continue;
     var m=line.match(/^(?:[\d.]+[wkWK万千]?\s+)?(.{2,40}?)\s+(公开|私有|来自|分享|官方|已上架|部分人可见)(\s|$)/);
     if(m)return clean(m[1]);
     if(line.length<=32&&!/。|，|；/.test(line))return clean(line.replace(/^[\d.]+[wkWK万千]?\s+/,''));
   }
   return '';
 }
 function add(name,desc,href){
   name=clean(name).replace(/^[^\u4e00-\u9fa5A-Za-z0-9]+/,'').replace(/\s+\d+(\.\d+)?[万千]?$/,'');
   if(!name||name.length<2||name.length>40||bad.test(name))return;
   if(/我是|可以帮你|有什么问题|请输入|和Portal一起工作|搜索专家|说说你想做什么/.test(name))return;
   if(/^\d+$/.test(name))return;
   if(seen[name])return; seen[name]=1;
   desc=clean(desc).replace(/召唤|开始对话/g,' ');
   var ni=desc.indexOf(name);
   if(ni>=0&&ni<60)desc=desc.slice(ni+name.length).trim();
   desc=desc.replace(/^(公开|私有|部分人可见)\s+/,'').replace(/^来自\s+\S+\s+/,'').slice(0,150);
   out.push({name:name,desc:desc,href:href||''});
 }
 function hrefOf(el){
   var a=el.querySelector?el.querySelector('a[href]'):null;
   if(a&&a.href&&/expert|asset|chat|agent/.test(a.href))return a.href;
   var p=el;
   for(var i=0;i<4&&p;i++){if(p.tagName==='A'&&p.href)return p.href;p=p.parentElement;}
   return '';
 }
 var btns=[].slice.call(document.querySelectorAll('button,a,[role=button],div,span'));
 btns.forEach(function(b){
   var bt=clean(b.innerText);
   if(!/^(召唤|使用|开始对话|去使用|立即召唤)$/.test(bt))return;
   var r=b.getBoundingClientRect(); if(r.width<=0||r.height<=0||r.left<200)return;
   var el=b;
   for(var i=0;i<7&&el;i++){
     el=el.parentElement; if(!el)break;
     var er=el.getBoundingClientRect();
     if(er.width<170||er.width>760||er.height<56||er.height>480)continue;
     var lines=(el.innerText||'').split('\n').map(clean).filter(Boolean);
     if(lines.length<2||lines.length>12)continue;
     var name=parseName(lines);
     if(!name||bad.test(name))continue;
     if(samples.length<14)samples.push(lines.join(' | ')+' @'+Math.round(er.left)+','+Math.round(er.top)+' '+Math.round(er.width)+'x'+Math.round(er.height));
     add(name,lines.join(' '),hrefOf(el));
     break;
   }
 });
 var els=[].slice.call(document.querySelectorAll('div,li,article,section'));
 els.forEach(function(e){
   var r=e.getBoundingClientRect();
   if(r.left<230||r.width<170||r.width>580||r.height<64||r.height>400)return;
   var t=(e.innerText||'').trim(); if(!t||t.length>360)return;
   if(!/召唤|开始对话/.test(t))return;
   var lines=t.split('\n').map(clean).filter(Boolean);
   if(lines.length<2||lines.length>9)return;
   var nm=parseName(lines); if(!nm)return;
   add(nm,lines.join(' '),hrefOf(e));
 });
 return JSON.stringify({url:location.href,items:out,samples:samples,bodyHead:(document.body?document.body.innerText.slice(0,800):'')});
})()";

        private const string ScrollPortalJs = @"(function(){var moved=0;
 function sc(el){try{var b=el.scrollTop;el.scrollTop=b+780;if(el.scrollTop>b)moved++;}catch(e){}}
 [].slice.call(document.querySelectorAll('*')).forEach(function(e){if(e.scrollHeight>e.clientHeight+140&&e.clientHeight>220)sc(e);});
 window.scrollBy(0,780);return moved;})()";

        private const string ScrollPortalTopJs = @"(function(){
 [].slice.call(document.querySelectorAll('*')).forEach(function(e){try{if(e.scrollHeight>e.clientHeight+40)e.scrollTop=0;}catch(x){}});
 window.scrollTo(0,0);return 'top';})()";

        private async Task<int> CollectExpertsOnce(string source, Dictionary<string, Dictionary<string, object>> byName, List<string> order, List<string> dbg)
        {
            int added = 0;
            try
            {
                string res = await portalWebView.CoreWebView2.ExecuteScriptAsync(CollectExpertsJs);
                string inner = "";
                try { inner = json.Deserialize<string>(res) ?? "{}"; } catch { inner = "{}"; }
                var parsed = json.Deserialize<Dictionary<string, object>>(inner);
                if (parsed != null && parsed.ContainsKey("items"))
                {
                    var items = parsed["items"] as System.Collections.ArrayList;
                    if (items != null)
                    {
                        foreach (object o in items)
                        {
                            var d = o as Dictionary<string, object>;
                            if (d == null) continue;
                            string name = d.ContainsKey("name") ? Convert.ToString(d["name"]).Trim() : "";
                            if (name.Length < 2) continue;
                            string key = name.Replace(" ", "").ToLowerInvariant();
                            if (!byName.ContainsKey(key))
                            {
                                var entry = new Dictionary<string, object> {
                                    { "name", name },
                                    { "desc", d.ContainsKey("desc") ? Convert.ToString(d["desc"]) : "" },
                                    { "href", d.ContainsKey("href") ? Convert.ToString(d["href"]) : "" },
                                    { "source", source } };
                                byName[key] = entry;
                                order.Add(key);
                                added++;
                            }
                            else
                            {
                                var old = byName[key];
                                string oldHref = old.ContainsKey("href") ? Convert.ToString(old["href"]) : "";
                                string newHref = d.ContainsKey("href") ? Convert.ToString(d["href"]) : "";
                                if (oldHref.Length == 0 && newHref.Length > 0) old["href"] = newHref;
                                string oldDesc = old.ContainsKey("desc") ? Convert.ToString(old["desc"]) : "";
                                string newDesc = d.ContainsKey("desc") ? Convert.ToString(d["desc"]) : "";
                                if (newDesc.Length > oldDesc.Length) old["desc"] = newDesc;
                            }
                        }
                    }
                }
                if (dbg != null && parsed != null)
                {
                    dbg.Add(source + " url=" + (parsed.ContainsKey("url") ? Convert.ToString(parsed["url"]) : "") + " total=" + order.Count);
                    try
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine("== " + source + " " + (parsed.ContainsKey("url") ? Convert.ToString(parsed["url"]) : ""));
                        if (parsed.ContainsKey("samples"))
                        {
                            var ss = parsed["samples"] as System.Collections.ArrayList;
                            if (ss != null) foreach (object s in ss) sb.AppendLine(Convert.ToString(s));
                        }
                        sb.AppendLine("-- bodyHead --");
                        sb.AppendLine(parsed.ContainsKey("bodyHead") ? Convert.ToString(parsed["bodyHead"]) : "");
                        File.AppendAllText(Path.Combine(DataDir, "experts-raw.txt"), sb.ToString(), Encoding.UTF8);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { if (dbg != null) dbg.Add(source + " collect error: " + ex.Message); }
            return added;
        }

        private async Task WaitForExpertCards(WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    string r = await wv.CoreWebView2.ExecuteScriptAsync(
                        "(function(){var n=0;[].slice.call(document.querySelectorAll('button,div,span')).forEach(function(e){if((e.innerText||'').trim()==='召唤')n++;});return n;})()");
                    int n = 0;
                    try { n = int.Parse(Regex.Match(r ?? "0", @"\d+").Value); } catch { }
                    if (n >= 3) return;
                }
                catch { }
                await Task.Delay(600);
            }
        }

        private async Task CrawlExpertsHere(string source, Dictionary<string, Dictionary<string, object>> byName, List<string> order, List<string> dbg)
        {
            await WaitForExpertCards();
            int noNew = 0;
            for (int round = 0; round < 90; round++)
            {
                int added = await CollectExpertsOnce(source, byName, order, round == 0 ? dbg : null);
                if (added == 0) noNew++; else noNew = 0;
                if (noNew >= 7) break;
                // click load-more style buttons if present
                try
                {
                    string lm = await portalWebView.CoreWebView2.ExecuteScriptAsync(
                        "(function(){var els=[].slice.call(document.querySelectorAll('button,div,span,a'));var c=els.filter(function(e){var t=(e.innerText||'').trim();var r=e.getBoundingClientRect();return /^(加载更多|展开更多|查看更多)$/.test(t)&&r.width>0&&r.height>0&&r.left>=230;});if(!c.length)return '';var r=c[0].getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);})()");
                    string coords = "";
                    try { coords = json.Deserialize<string>(lm) ?? ""; } catch { }
                    var m = Regex.Match(coords, @"(\d+),(\d+)");
                    if (m.Success) { await CdpClick(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value)); await Task.Delay(1200); }
                }
                catch { }
                try { await portalWebView.CoreWebView2.ExecuteScriptAsync(ScrollPortalJs); } catch { }
                await Task.Delay(1300);
            }
            if (dbg != null) dbg.Add(source + " crawl done total=" + order.Count);
        }

        private async Task<bool> ClickPortalChip(string text, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            string tj = json.Serialize(text);
            string script = "(function(){var want=" + tj + ";var els=[].slice.call(document.querySelectorAll('button,div,span,li,a,[role=button],[role=tab]'));"
                + "var cand=els.filter(function(e){var t=(e.innerText||'').trim();var r=e.getBoundingClientRect();return t===want&&r.width>0&&r.height>0&&r.left>=225&&r.width<320&&r.height<90;})"
                + ".sort(function(a,b){var ra=a.getBoundingClientRect(),rb=b.getBoundingClientRect();return (ra.width*ra.height)-(rb.width*rb.height);});"
                + "if(!cand.length)return '';cand[0].scrollIntoView({block:'center'});var r=cand[0].getBoundingClientRect();return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);})()";
            string res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            string coords = "";
            try { coords = json.Deserialize<string>(res) ?? ""; } catch { }
            var m = Regex.Match(coords, @"(\d+),(\d+)");
            if (!m.Success) return false;
            await Task.Delay(700);
            res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            try { coords = json.Deserialize<string>(res) ?? ""; } catch { }
            m = Regex.Match(coords, @"(\d+),(\d+)");
            if (!m.Success) return false;
            await CdpClick(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), wv);
            await Task.Delay(1800);
            return true;
        }

        private async Task<int> SyncExpertsFromPlazaApi(Dictionary<string, Dictionary<string, object>> byName, List<string> order, List<string> dbg)
        {
            int added = 0;
            try
            {
                await NavigatePortal("https://example.com/asset-market?type=expert");
                string js = @"window.__expertsApi='pending';(async function(){
 var out=[];var page=1;var total=0;
 while(page<=20){
   var r=await fetch('/portal-plaza/api/web/plaza-asset?asset_type=expert&page='+page+'&page_size=100',{credentials:'include'});
   var j=await r.json();
   if(!j||!j.data||!j.data.items||!j.data.items.length)break;
   total=j.data.total||0;
   j.data.items.forEach(function(it){
     out.push({name:it.plaza_name||'',desc:(it.plaza_description||'').replace(/\s+/g,' ').slice(0,150),
       href:'https://example.com/expert/'+it.asset_id,source:'资源广场',
       owner:it.asset_owner_name||'',
       tags:(it.plaza_tags||[]).map(function(t){return t.tag_name;}).join('、')});
   });
   if(out.length>=total)break;
   page++;
 }
 window.__expertsApi=JSON.stringify({total:total,items:out});
})().catch(function(e){window.__expertsApi='ERR '+e;});'started'";
                await portalWebView.CoreWebView2.ExecuteScriptAsync(js);
                string inner = "";
                for (int i = 0; i < 60; i++)
                {
                    await Task.Delay(700);
                    string r = await portalWebView.CoreWebView2.ExecuteScriptAsync("window.__expertsApi||''");
                    try { inner = json.Deserialize<string>(r) ?? ""; } catch { inner = ""; }
                    if (inner.Length > 0 && inner != "pending") break;
                }
                if (inner.StartsWith("ERR")) { dbg.Add("plaza api " + inner); return 0; }
                var parsed = json.Deserialize<Dictionary<string, object>>(inner);
                if (parsed == null) return 0;
                dbg.Add("plaza api total=" + (parsed.ContainsKey("total") ? Convert.ToString(parsed["total"]) : "?"));
                var items = parsed.ContainsKey("items") ? parsed["items"] as System.Collections.ArrayList : null;
                if (items == null) return 0;
                foreach (object o in items)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null || !d.ContainsKey("name")) continue;
                    string name = Convert.ToString(d["name"]).Trim();
                    if (name.Length < 2) continue;
                    string key = name.Replace(" ", "").ToLowerInvariant();
                    if (!byName.ContainsKey(key))
                    {
                        byName[key] = d;
                        order.Add(key);
                        added++;
                    }
                    else
                    {
                        // enrich existing with direct href/desc
                        var old = byName[key];
                        if (d.ContainsKey("href")) old["href"] = d["href"];
                        if (d.ContainsKey("owner")) old["owner"] = d["owner"];
                        if (d.ContainsKey("tags")) old["tags"] = d["tags"];
                        string od = old.ContainsKey("desc") ? Convert.ToString(old["desc"]) : "";
                        string nd = d.ContainsKey("desc") ? Convert.ToString(d["desc"]) : "";
                        if (nd.Length > od.Length) old["desc"] = nd;
                    }
                }
                dbg.Add("plaza api added=" + added + " totalNow=" + order.Count);
                return items.Count;
            }
            catch (Exception ex) { dbg.Add("plaza api error: " + ex.Message); }
            return added;
        }

        private async void PortalExpertsList(string id)
        {
            // P0冻结：离屏网页驱动入口硬关闭。公司专家/模型只走原生网关（待官方开通），
            // 不兜底到任何专家、不以回复非空/长度判定通过。
            await Task.Delay(0);
            Reply(id, new Dictionary<string, object> { { "ok", false }, { "code", "BLOCKED_PENDING_OFFICIAL" }, { "error", "Desktop Agent 官方专家列表接口未接通；本地缓存保持不变" }, { "experts", new object[0] } });
        }

        private string ExpertHrefFromFile(string expert)
        {
            try
            {
                string p = Path.Combine(DataDir, "company-experts.json");
                if (!File.Exists(p)) return "";
                var root = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(p, Encoding.UTF8));
                if (root == null || !root.ContainsKey("experts")) return "";
                var items = root["experts"] as System.Collections.ArrayList;
                if (items == null) return "";
                foreach (object o in items)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) continue;
                    string name = d.ContainsKey("name") ? Convert.ToString(d["name"]) : "";
                    if (name == expert && d.ContainsKey("href")) return Convert.ToString(d["href"]);
                }
            }
            catch { }
            return "";
        }

        // Find the summon/use button inside the card whose title matches expert; scroll it into view; return coords or ""
        private async Task<string> FindExpertSummonCoords(string expert, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            string tj = json.Serialize(expert);
            string script = @"(function(){var want=" + tj + @";
 function clean(s){return (s||'').replace(/\s+/g,' ').trim();}
 var heads=[].slice.call(document.querySelectorAll('h3[title],h3'));
 for(var h=0;h<heads.length;h++){
   var hn=clean(heads[h].getAttribute('title')||heads[h].innerText);
   if(hn!==want)continue;
   var card=heads[h];
   for(var u=0;u<6&&card;u++){card=card.parentElement;if(!card)break;
     var bs=[].slice.call(card.querySelectorAll('button,div,span')).filter(function(e){return /^(召唤|使用|开始对话)$/.test(clean(e.innerText));});
     if(bs.length){bs[0].scrollIntoView({block:'center'});var br=bs[0].getBoundingClientRect();if(br.width>0&&br.height>0)return Math.round(br.left+br.width/2)+','+Math.round(br.top+br.height/2);}
   }
 }
 var btns=[].slice.call(document.querySelectorAll('button'));if(btns.length<3)btns=[].slice.call(document.querySelectorAll('button,a,[role=button],div,span'));
 var best=null,bestScore=-1;
 btns.forEach(function(b){
   var bt=clean(b.innerText);
   if(!/^(召唤|使用|开始对话|去使用|立即召唤)$/.test(bt))return;
   var r=b.getBoundingClientRect(); if(r.width<=0||r.height<=0||r.left<200)return;
   var el=b;
   for(var i=0;i<7&&el;i++){
     el=el.parentElement; if(!el)break;
     var er=el.getBoundingClientRect();
     if(er.width<170||er.width>760||er.height<56||er.height>480)continue;
     var lines=(el.innerText||'').split('\n').map(clean).filter(Boolean);
     if(lines.length<1)continue;
     var name='';
     for(var j=0;j<lines.length-1;j++){if(lines[j]==='召唤'&&lines[j+1].length>=2&&lines[j+1].length<=40){name=lines[j+1];break;}}
     if(!name&&lines[0]==='专家'){for(var j2=1;j2<Math.min(lines.length,6);j2++){var l=lines[j2];if(/^[\d.]+[wkWK万千]?$/.test(l)||/出品$/.test(l))continue;if(l.length>=2&&l.length<=40){name=l;break;}}}
     if(!name){for(var j3=0;j3<Math.min(lines.length,5);j3++){var line=clean(lines[j3]);if(!line||/^[\d.]+[wkWK万千]?$/.test(line))continue;var mm=line.match(/^(?:[\d.]+[wkWK万千]?\s+)?(.{2,40}?)\s+(公开|私有|来自|分享|官方|已上架|部分人可见)(\s|$)/);if(mm){name=clean(mm[1]);break;}if(line.length<=32&&!/。|，|；/.test(line)){name=clean(line.replace(/^[\d.]+[wkWK万千]?\s+/,''));break;}}}
     if(!name)continue;
     var score=-1;
     if(name===want)score=100;
     else if(name.indexOf(want)>=0||want.indexOf(name)>=0)score=60;
     if(score>bestScore){bestScore=score;best=b;}
     break;
   }
 });
 if(!best||bestScore<0)return '';
 best.scrollIntoView({block:'center'});
 var r=best.getBoundingClientRect();
 return Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2);
})()";
            string res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            string coords = "";
            try { coords = json.Deserialize<string>(res) ?? ""; } catch { }
            return coords;
        }

        private async Task<bool> TrySummonExpertOnPage(string expert, int scrollRounds, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            for (int round = 0; round < scrollRounds; round++)
            {
                string coords = await FindExpertSummonCoords(expert, wv);
                var m = Regex.Match(coords ?? "", @"(\d+),(\d+)");
                if (m.Success)
                {
                    await Task.Delay(250);
                    // re-read coords after scrollIntoView settles
                    coords = await FindExpertSummonCoords(expert, wv);
                    m = Regex.Match(coords ?? "", @"(\d+),(\d+)");
                    if (m.Success)
                    {
                        await CdpClick(double.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value), wv);
                        await Task.Delay(1200);
                        return true;
                    }
                }
                try { await wv.CoreWebView2.ExecuteScriptAsync(ScrollPortalJs); } catch { }
                await Task.Delay(600);
            }
            return false;
        }

        private async Task<bool> SearchExpertOnPage(string expert, WebView2 wv = null)
        {
            if (wv == null) wv = portalWebView;
            string tj = json.Serialize(expert);
            string script = @"(function(){var want=" + tj + @";
 var inputs=[].slice.call(document.querySelectorAll('input'));
 var el=null;
 for(var i=0;i<inputs.length;i++){var ph=inputs[i].placeholder||'';if(/搜索|专家|名称/.test(ph)){el=inputs[i];break;}}
 if(!el)return 'no-search';
 el.focus();
 var setter=Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el),'value');
 if(setter&&setter.set)setter.set.call(el,want);else el.value=want;
 el.dispatchEvent(new Event('input',{bubbles:true}));
 el.dispatchEvent(new Event('change',{bubbles:true}));
 el.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));
 return 'searched';})()";
            string res = await wv.CoreWebView2.ExecuteScriptAsync(script);
            bool ok = res != null && res.Contains("searched");
            if (ok) await Task.Delay(2000);
            return ok;
        }

        private void ExpertLog(string s)
        {
            try { File.AppendAllText(Path.Combine(DataDir, "expert-chat-debug.txt"), DateTime.Now.ToString("HH:mm:ss") + " " + s + "\n", Encoding.UTF8); } catch { }
        }

        private async Task<string> ExpertChatCore(string expert, string prompt, WebView2 wv)
        {
            if (wv == null) wv = portalWebView;
            bool picked = false;
            string href = ExpertHrefFromFile(expert);
            if (!string.IsNullOrEmpty(href) && href.StartsWith("https://example.com"))
            {
                await NavigatePortal(href, wv);
                string bodyJson = await wv.CoreWebView2.ExecuteScriptAsync("document.body ? document.body.innerText.slice(0,3000) : ''");
                string body = "";
                try { body = json.Deserialize<string>(bodyJson) ?? ""; } catch { }
                if (body.Contains(expert)) picked = true;
            }
            if (!picked)
            {
                // experts page search is global (all open experts), fastest path
                await NavigatePortal("https://example.com/experts", wv);
                await WaitForExpertCards(wv);
                if (await SearchExpertOnPage(expert, wv))
                    picked = await TrySummonExpertOnPage(expert, 5, wv);
                ExpertLog("experts search picked=" + picked + " " + expert);
                if (!picked)
                {
                    await NavigatePortal("https://example.com/experts", wv);
                    await WaitForExpertCards(wv);
                    picked = await TrySummonExpertOnPage(expert, 5, wv);
                    ExpertLog("experts scroll picked=" + picked + " " + expert);
                }
            }
            if (!picked)
            {
                await NavigatePortal("https://example.com/asset-market?type=expert", wv);
                await WaitForExpertCards(wv);
                picked = await TrySummonExpertOnPage(expert, 15, wv);
                ExpertLog("asset scroll picked=" + picked + " " + expert);
            }
            if (!picked)
                throw new Exception("Desktop Agent专家页和资源广场都没找到「" + expert + "」的召唤按钮，请先点同步全部专家刷新名单");
            await Task.Delay(500);
            string hasInput = await wv.CoreWebView2.ExecuteScriptAsync("!!(document.querySelector('textarea')||document.querySelector('[contenteditable=\"true\"]'))");
            if (hasInput == null || !hasInput.Contains("true"))
            {
                bool c = await ClickPortalChip("召唤", wv);
                if (!c) c = await ClickPortalChip("开始对话", wv);
                if (!c) c = await ClickPortalChip("使用", wv);
                await Task.Delay(1500);
            }
            ExpertLog("sending prompt to " + expert + " url=" + (wv.CoreWebView2.Source ?? ""));
            string tail = await SendInPortalAndWait(prompt, wv);
            ExpertLog("reply " + expert + " len=" + tail.Length);
            return tail;
        }

        private async void PortalExpertChat(string id, string expert, string prompt)
        {
            // P0冻结：离屏网页驱动入口硬关闭。公司专家/模型只走原生网关（待官方开通），
            // 不兜底到任何专家、不以回复非空/长度判定通过。
            await Task.Delay(0);
            Reply(id, new Dictionary<string, object> { { "ok", false }, { "code", string.IsNullOrEmpty(expert) ? "BLOCKED_NO_ID" : "BLOCKED_PENDING_OFFICIAL" }, { "error", "公司专家原生接口未接通；不兜底到康哥专家、不离屏冒充回复" } });
        }

        private async Task<List<WebView2>> EnsurePortalPool(int count)
        {
            await EnsurePortalWebReady();
            if (portalEnv == null)
                portalEnv = await CoreWebView2Environment.CreateAsync(null, Path.Combine(DataDir, "WebView2-Portal"));
            while (portalPool.Count < count)
            {
                int idx = portalPool.Count;
                var form = new Form
                {
                    Text = "Desktop Agent 专家试验 " + (idx + 1),
                    Width = 1400, Height = 900,
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-1880, 40),
                    ShowInTaskbar = false,
                    BackColor = ColorTranslator.FromHtml("#F6F6F3")
                };
                var wv = new WebView2 { Dock = DockStyle.Fill };
                form.Controls.Add(wv);
                form.Show();
                await wv.EnsureCoreWebView2Async(portalEnv);
                wv.CoreWebView2.Navigate("https://example.com/experts");
                portalPool.Add(wv);
                ExpertLog("pool worker " + (idx + 1) + " ready");
            }
            this.BringToFront();
            return portalPool;
        }

        private async void PortalTestExpertsBatch(string id, System.Collections.ArrayList names)
        {
            // P0冻结：离屏网页驱动入口硬关闭。公司专家/模型只走原生网关（待官方开通），
            // 不兜底到任何专家、不以回复非空/长度判定通过。
            await Task.Delay(0);
            Reply(id, new Dictionary<string, object> { { "ok", false }, { "code", "BLOCKED_PENDING_OFFICIAL" }, { "error", "专家批量试验只走原生网关判定门；无 expertId 记 BLOCKED_NO_ID，真实通过=0" }, { "results", new object[0] } });
        }

        private Task<string> RunOnUi(Func<Task<string>> fn)
        {
            var tcs = new TaskCompletionSource<string>();
            BeginInvoke(new Action(async () =>
            {
                try { tcs.SetResult(await fn()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }));
            return tcs.Task;
        }

        private async void PortalCompanyChat(string id, string prompt, string model = "")
        {
            // P0冻结：离屏网页驱动入口硬关闭。公司专家/模型只走原生网关（待官方开通），
            // 不兜底到任何专家、不以回复非空/长度判定通过。
            await Task.Delay(0);
            Reply(id, new Dictionary<string, object> { { "ok", false }, { "code", "BLOCKED_PENDING_OFFICIAL" }, { "error", "外部模型原生接口未接通；不离屏驱动网页冒充 Agent 内调用" } });
        }

        private string HermesChat(string prompt)
        {
            /* Desktop Agent 桌面端底座 = Hermes Agent 全套（NousResearch/hermes-agent，.\hermes 程序，.\data 数据） */
            string promptFile = Path.Combine(@"E:\AppCache\Hermes", "portal-prompt.txt");
            File.WriteAllText(promptFile, prompt, Encoding.UTF8);
            string ps = "$env:HERMES_HOME='.\data'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; "
                + "& '.\hermes\bin\hermes.exe' chat -Q --oneshot --query-file '.\data\\portal-prompt.txt'";
            var psi = new ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps.Replace("\"", "\\\"") + "\"")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
            using (var p = Process.Start(psi))
            {
                string outText = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(240000)) { try { p.Kill(); } catch { } throw new Exception("Hermes超时240秒"); }
                outText = (outText ?? "").Trim();
                if (outText.Length == 0) throw new Exception("Hermes无输出 " + p.StandardError.ReadToEnd());
                return outText;
            }
        }

        private string DecryptCfg(string key)
        {
            var cfg = ReadConfig();
            if (!cfg.ContainsKey(key)) return null;
            try {
                byte[] dec = ProtectedData.Unprotect(Convert.FromBase64String(Convert.ToString(cfg[key])), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(dec);
            } catch { return null; }
        }

        private void PushImConnector(object payload)
        {
            string script = "window.__imConnectorEvent && window.__imConnectorEvent(" + json.Serialize(payload) + ");";
            try { BeginInvoke(new Action(() => { if (web.CoreWebView2 != null) web.CoreWebView2.ExecuteScriptAsync(script); })); } catch { }
        }

        private void StopImConnectorBot()
        {
            lock (imConnectorLock)
            {
                if (imConnectorProc != null)
                {
                    try { if (!imConnectorProc.HasExited) imConnectorProc.Kill(); } catch { }
                    imConnectorProc = null;
                }
            }
        }

        private void StartImConnectorBot()
        {
            string botId = DecryptCfg("imConnectorBotIdEnc");
            string secret = DecryptCfg("imConnectorSecretEnc");
            StopImConnectorBot();
            if (string.IsNullOrEmpty(botId) || string.IsNullOrEmpty(secret))
            {
                imConnectorState = "未接通";
                imConnectorDetail = "未接通：还没填企业通讯智能机器人 Bot ID/Secret";
                return;
            }
            string node = @"C:\Program Files\nodejs\node.exe";
            string script = Path.Combine(AppDir, "imConnector-bot.js");
            if (!File.Exists(node) || !File.Exists(script))
            {
                imConnectorState = "未接通";
                imConnectorDetail = "未接通：本机 Node 或 imConnector-bot.js 缺失";
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(node, "\"" + script + "\"")
                {
                    WorkingDirectory = AppDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                var p = Process.Start(psi);
                lock (imConnectorLock) { imConnectorProc = p; }
                imConnectorState = "连接中";
                imConnectorDetail = "连接中：正在建立企业通讯智能机器人长连接";
                p.StandardInput.WriteLine(json.Serialize(new Dictionary<string, object> { { "bot_id", botId }, { "secret", secret } }));
                p.StandardInput.Flush();
                Task.Run(() =>
                {
                    try
                    {
                        string line;
                        while ((line = p.StandardOutput.ReadLine()) != null)
                        {
                            Dictionary<string, object> ev;
                            try { ev = json.Deserialize<Dictionary<string, object>>(line); } catch { continue; }
                            string type = S(ev, "type");
                            if (type == "status")
                            {
                                string st = S(ev, "state");
                                imConnectorState = st == "connected" ? "已接通" : (st == "connecting" ? "连接中" : "未接通");
                                imConnectorDetail = S(ev, "detail");
                                PushImConnector(new Dictionary<string, object> { { "type", "status" }, { "state", imConnectorState }, { "detail", imConnectorDetail } });
                            }
                            else if (type == "message")
                            {
                                OnImConnectorMessage(ev);
                            }
                        }
                    }
                    catch { }
                    if (imConnectorState == "已接通" || imConnectorState == "连接中")
                    {
                        imConnectorState = "未接通";
                        imConnectorDetail = "未接通：长连接进程退出，重启应用或重新保存凭证再连";
                        PushImConnector(new Dictionary<string, object> { { "type", "status" }, { "state", imConnectorState }, { "detail", imConnectorDetail } });
                    }
                });
                Task.Run(() => { try { p.StandardError.ReadToEnd(); } catch { } });
            }
            catch (Exception ex)
            {
                imConnectorState = "未接通";
                imConnectorDetail = "未接通：长连接启动失败 " + ex.Message;
            }
        }

        private List<Dictionary<string, object>> LoadInbox()
        {
            try
            {
                string t = ReadData("imConnector-inbox.json");
                if (string.IsNullOrEmpty(t)) return new List<Dictionary<string, object>>();
                var arr = json.Deserialize<ArrayList>(t);
                var list = new List<Dictionary<string, object>>();
                if (arr != null) foreach (var o in arr) { var d = o as Dictionary<string, object>; if (d != null) list.Add(d); }
                return list;
            }
            catch { return new List<Dictionary<string, object>>(); }
        }

        private void SaveInbox(List<Dictionary<string, object>> list)
        {
            Directory.CreateDirectory(DataDir);
            if (list.Count > 200) list = list.GetRange(list.Count - 200, 200);
            File.WriteAllText(Path.Combine(DataDir, "imConnector-inbox.json"), json.Serialize(list.ToArray()), Encoding.UTF8);
        }

        private void OnImConnectorMessage(Dictionary<string, object> ev)
        {
            string msgid = S(ev, "msgid");
            string content = S(ev, "content");
            var entry = new Dictionary<string, object> {
                { "id", msgid },
                { "time", S(ev, "time") },
                { "chattype", S(ev, "chattype") },
                { "userid", S(ev, "userid") },
                { "msgtype", S(ev, "msgtype") },
                { "content", content },
                { "draft", "" },
                { "draftState", "生成中" }
            };
            lock (imConnectorLock)
            {
                var list = LoadInbox();
                foreach (var e in list) if (S(e, "id") == msgid) return; // dedupe
                list.Add(entry);
                SaveInbox(list);
            }
            PushImConnector(new Dictionary<string, object> { { "type", "message" }, { "entry", entry } });
            try { BeginInvoke(new Action(() => { if (tray != null) tray.ShowBalloonTip(6000, "企业通讯机器人收到消息", "草稿生成中，打开 Desktop Agent 连接页查看（未自动发送）", ToolTipIcon.Info); })); } catch { }
            Task.Run(() =>
            {
                string draft;
                try { draft = DeepSeekDraft(content); }
                catch (Exception ex) { draft = ""; entry["draftState"] = "生成失败：" + ex.Message; }
                if (draft.Length > 0) { entry["draft"] = draft; entry["draftState"] = "草稿未发送"; }
                lock (imConnectorLock)
                {
                    var list = LoadInbox();
                    for (int i = 0; i < list.Count; i++) if (S(list[i], "id") == msgid) list[i] = entry;
                    SaveInbox(list);
                }
                PushImConnector(new Dictionary<string, object> { { "type", "draft" }, { "entry", entry } });
            });
        }

        private string DeepSeekDraft(string content)
        {
            string key = GetKey();
            if (string.IsNullOrEmpty(key)) throw new Exception("还没填 DeepSeek Key");
            var cfg = ReadConfig();
            string model = cfg.ContainsKey("dsModel") ? Convert.ToString(cfg["dsModel"]) : "deepseek-flash";
            if (model != "deepseek-flash" && model != "deepseek-v4-pro") model = "deepseek-flash";
            string memory = ReadData("memory.json");
            if (memory.Length > 2000) memory = memory.Substring(0, 2000);
            var messages = new object[] {
                new Dictionary<string, object> { { "role", "system" }, { "content",
                    "你是本地房产经纪人用户的回复草稿助手。只生成回复草稿，绝不声称已发送。口语化、简短、像真人经纪人；不承诺价格/成交/学区，先核实再报价；客户问房先确认在售和最新报价，再追问自住还是给孩子老人、预算、几居、时间。结尾留一个好回答的问题。只输出草稿正文，不要解释。用户记忆参考：" + memory } },
                new Dictionary<string, object> { { "role", "user" }, { "content", "企业通讯收到的消息：" + content } }
            };
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create("https://api.deepseek.com/chat/completions");
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Headers["Authorization"] = "Bearer " + key;
            req.Timeout = 120000;
            var bodyObj = new Dictionary<string, object> { { "model", model }, { "messages", messages }, { "stream", false } };
            byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(bodyObj));
            req.ContentLength = bytes.Length;
            using (var s2 = req.GetRequestStream()) s2.Write(bytes, 0, bytes.Length);
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                var parsed = json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                var choices = parsed["choices"] as ArrayList;
                var first = choices[0] as Dictionary<string, object>;
                var message = first["message"] as Dictionary<string, object>;
                return Convert.ToString(message["content"]).Trim();
            }
        }

        private void DeepSeekChat(string id, Dictionary<string, object> msg)
        {
            string model = S(msg, "model");
            if (model != "deepseek-flash" && model != "deepseek-v4-pro") model = "deepseek-flash";
            var messages = new List<object>();
            if (msg.ContainsKey("messages") && msg["messages"] is ArrayList)
            {
                foreach (var item in (ArrayList)msg["messages"])
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string role = S(d, "role");
                    if (role != "system" && role != "user" && role != "assistant") role = "user";
                    messages.Add(new Dictionary<string, object> { { "role", role }, { "content", S(d, "content") } });
                }
            }
            if (messages.Count == 0)
                messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", S(msg, "prompt") } });

            Task.Run(() =>
            {
                try
                {
                    string key = GetKey();
                    if (string.IsNullOrEmpty(key))
                        throw new Exception("还没填 DeepSeek Key，去连接页填一下就能真实调用");
                    ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                    var req = (HttpWebRequest)WebRequest.Create("https://api.deepseek.com/chat/completions");
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Headers["Authorization"] = "Bearer " + key;
                    req.Timeout = 180000;
                    req.ReadWriteTimeout = 180000;
                    var bodyObj = new Dictionary<string, object> {
                        { "model", model },
                        { "messages", messages.ToArray() },
                        { "stream", true }
                    };
                    byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(bodyObj));
                    req.ContentLength = bytes.Length;
                    using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                    var full = new StringBuilder();
                    using (var resp = req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (!line.StartsWith("data:")) continue;
                            string data = line.Substring(5).Trim();
                            if (data == "[DONE]") break;
                            try
                            {
                                var parsed = json.Deserialize<Dictionary<string, object>>(data);
                                var choices = parsed["choices"] as ArrayList;
                                if (choices == null || choices.Count == 0) continue;
                                var first = choices[0] as Dictionary<string, object>;
                                if (first == null) continue;
                                var delta = first.ContainsKey("delta") ? first["delta"] as Dictionary<string, object> : null;
                                string chunk = delta != null && delta.ContainsKey("content") ? Convert.ToString(delta["content"]) : "";
                                if (chunk.Length > 0)
                                {
                                    full.Append(chunk);
                                    string c = chunk;
                                    BeginInvoke(new Action(() => StreamChunk(id, c)));
                                }
                            }
                            catch { }
                        }
                    }
                    if (full.Length == 0) throw new Exception("模型没有返回内容，稍后再试");
                    string text = full.ToString();
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "text", text }, { "model", model } })));
                }
                catch (WebException wex)
                {
                    string detail = wex.Message;
                    try
                    {
                        if (wex.Response != null)
                        {
                            using (var sr = new StreamReader(wex.Response.GetResponseStream(), Encoding.UTF8))
                            {
                                string body = sr.ReadToEnd();
                                var parsed = json.Deserialize<Dictionary<string, object>>(body);
                                if (parsed != null && parsed.ContainsKey("error"))
                                {
                                    var err = parsed["error"] as Dictionary<string, object>;
                                    if (err != null && err.ContainsKey("message")) detail = Convert.ToString(err["message"]);
                                }
                            }
                            var http = wex.Response as HttpWebResponse;
                            if (http != null && (int)http.StatusCode == 401) detail = "Key 不对或已失效（401），去连接页重新填";
                            else if (http != null && (int)http.StatusCode == 402) detail = "DeepSeek 余额不足（402），充值后再试";
                            else if (http != null && (int)http.StatusCode == 429) detail = "调用太频繁被限流（429），等一会儿再试";
                        }
                    }
                    catch { }
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", detail } })));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", ex.Message } })));
                }
            });
        }


        private bool QwenHealth()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:18089/health");
                req.Timeout = 3000; req.ReadWriteTimeout = 3000;
                using (var resp = (HttpWebResponse)req.GetResponse())
                    return (int)resp.StatusCode == 200;
            }
            catch { return false; }
        }

        private void EnsureQwenServer()
        {
            if (QwenHealth()) return;
            var psi = new ProcessStartInfo("powershell",
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \".\local-model\start-local-model.ps1\"")
            { UseShellExecute = false, CreateNoWindow = true };
            Process.Start(psi);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 180000)
            {
                System.Threading.Thread.Sleep(2000);
                if (QwenHealth()) return;
            }
            throw new Exception("千问9B本地服务启动超时，看 .\data\local-model.log");
        }

        private void LocalQwenChat(string id, Dictionary<string, object> msg)
        {
            var messages = new List<object>();
            if (msg.ContainsKey("messages") && msg["messages"] is ArrayList)
            {
                foreach (var item in (ArrayList)msg["messages"])
                {
                    var d = item as Dictionary<string, object>;
                    if (d == null) continue;
                    string role = S(d, "role");
                    if (role != "system" && role != "user" && role != "assistant") role = "user";
                    string content = S(d, "content");
                    if (content.Length > 24000) content = content.Substring(content.Length - 24000);
                    messages.Add(new Dictionary<string, object> { { "role", role }, { "content", content } });
                }
            }
            if (messages.Count == 0)
                messages.Add(new Dictionary<string, object> { { "role", "user" }, { "content", S(msg, "prompt") } });
            Task.Run(() =>
            {
                try
                {
                    EnsureQwenServer();
                    var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:18089/v1/chat/completions");
                    req.Method = "POST";
                    req.ContentType = "application/json";
                    req.Timeout = 600000;
                    req.ReadWriteTimeout = 600000;
                    var bodyObj = new Dictionary<string, object> {
                        { "model", "qwen3.5-9b-local" },
                        { "messages", messages.ToArray() },
                        { "stream", true },
                        { "max_tokens", 2048 },
                        { "temperature", 0.7 },
                        { "chat_template_kwargs", new Dictionary<string, object> { { "enable_thinking", false } } }
                    };
                    byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(bodyObj));
                    req.ContentLength = bytes.Length;
                    using (var st = req.GetRequestStream()) st.Write(bytes, 0, bytes.Length);
                    var full = new StringBuilder();
                    using (var resp = req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (!line.StartsWith("data:")) continue;
                            string data = line.Substring(5).Trim();
                            if (data == "[DONE]") break;
                            try
                            {
                                var parsed = json.Deserialize<Dictionary<string, object>>(data);
                                var choices = parsed["choices"] as ArrayList;
                                if (choices == null || choices.Count == 0) continue;
                                var first = choices[0] as Dictionary<string, object>;
                                if (first == null) continue;
                                var delta = first.ContainsKey("delta") ? first["delta"] as Dictionary<string, object> : null;
                                string chunk = delta != null && delta.ContainsKey("content") && delta["content"] != null ? Convert.ToString(delta["content"]) : "";
                                if (chunk.Length > 0)
                                {
                                    full.Append(chunk);
                                    string c = chunk;
                                    BeginInvoke(new Action(() => StreamChunk(id, c)));
                                }
                            }
                            catch { }
                        }
                    }
                    string text = Regex.Replace(full.ToString(), "(?s)<think>.*?</think>", "").Trim();
                    if (text.Length == 0) throw new Exception("千问9B没有返回内容，稍后再试");
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "text", text }, { "model", "qwen3.5-9b-local" } })));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "error", "千问9B本地：" + ex.Message } })));
                }
            });
        }


        private List<object> KbSearchIndex(string query)
        {
            var hits = new List<object>();
            string idx = Path.Combine(DataDir, "kb", "chunks.jsonl");
            if (!File.Exists(idx) || string.IsNullOrWhiteSpace(query)) return hits;
            var terms = new List<string>();
            foreach (var t in Regex.Split(query, @"[\s，。？！、；：,.?!;:]+"))
                if (t.Length >= 2) terms.Add(t);
            if (terms.Count == 0) terms.Add(query.Trim());
            /* 中文长句拆二字词组提高召回 */
            var grams = new List<string>();
            foreach (var t in terms)
            {
                if (t.Length <= 4) { grams.Add(t); continue; }
                for (int i = 0; i + 2 <= t.Length; i += 2) grams.Add(t.Substring(i, 2));
            }
            var scored = new List<KeyValuePair<int, object>>();
            var sw = Stopwatch.StartNew();
            try
            {
                foreach (string line in File.ReadLines(idx, Encoding.UTF8))
                {
                    if (sw.ElapsedMilliseconds > 15000) break;
                    if (line.Length < 10) continue;
                    int score = 0;
                    foreach (var g in grams) if (line.Contains(g)) score += (g.Length >= 3 ? 3 : 1);
                    if (score < 2) continue;
                    try
                    {
                        var d = json.Deserialize<Dictionary<string, object>>(line);
                        string title = S(d, "title"); string path = S(d, "path"); string text = S(d, "text");
                        foreach (var g in grams) if (title.Contains(g)) score += 5;
                        string snippet = text.Length > 420 ? text.Substring(0, 420) : text;
                        scored.Add(new KeyValuePair<int, object>(score, new Dictionary<string, object> {
                            { "title", title }, { "path", path }, { "snippet", snippet.Replace("\\n", " ") } }));
                    }
                    catch { }
                }
            }
            catch { return hits; }
            scored.Sort((a, b) => b.Key.CompareTo(a.Key));
            var seen = new HashSet<string>();
            foreach (var kv in scored)
            {
                var d = (Dictionary<string, object>)kv.Value;
                string path = Convert.ToString(d["path"]);
                if (seen.Contains(path) && hits.Count >= 4) continue;
                seen.Add(path);
                hits.Add(kv.Value);
                if (hits.Count >= 8) break;
            }
            return hits;
        }

        private List<object> KbSearch(string query)
        {
            var hits = new List<object>();
            var idxHits = KbSearchIndex(query);
            if (idxHits.Count > 0) return idxHits;
            string root = @"F:\用户的房产知识库";
            if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(query)) return hits;
            var terms = new List<string>();
            foreach (var t in Regex.Split(query, @"[\s，。？！、；：,.?!;:]+"))
                if (t.Length >= 2) terms.Add(t);
            if (terms.Count == 0) terms.Add(query.Trim());
            var skip = new[] { "客户需求", "电话", "录音", "身份证", "银行卡", "客户资料" };
            var scored = new List<KeyValuePair<int, object>>();
            var sw = Stopwatch.StartNew();
            int scanned = 0;
            foreach (string file in EnumerateFilesSafe(root))
            {
                if (sw.ElapsedMilliseconds > 20000 || scanned > 6000) break;
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext != ".md" && ext != ".txt") continue;
                bool bad = false;
                foreach (var s in skip) if (file.Contains(s)) { bad = true; break; }
                if (bad) continue;
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length > 512 * 1024) continue;
                    scanned++;
                    string name = Path.GetFileNameWithoutExtension(file);
                    int score = 0;
                    foreach (var t in terms) if (name.Contains(t)) score += 5;
                    string content = null;
                    if (score == 0)
                    {
                        content = File.ReadAllText(file, Encoding.UTF8);
                        foreach (var t in terms) if (content.Contains(t)) score += 1;
                        if (score == 0) continue;
                    }
                    if (content == null) content = File.ReadAllText(file, Encoding.UTF8);
                    string snippet = "";
                    foreach (var t in terms)
                    {
                        int idx = content.IndexOf(t, StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            int start = Math.Max(0, idx - 80);
                            int len = Math.Min(320, content.Length - start);
                            snippet = content.Substring(start, len).Replace("\r", " ").Replace("\n", " ");
                            break;
                        }
                    }
                    if (snippet.Length == 0) snippet = content.Substring(0, Math.Min(320, content.Length)).Replace("\n", " ");
                    scored.Add(new KeyValuePair<int, object>(score, new Dictionary<string, object> {
                        { "title", name }, { "path", file }, { "snippet", snippet } }));
                }
                catch { }
            }
            scored.Sort((a, b) => b.Key.CompareTo(a.Key));
            for (int i = 0; i < Math.Min(8, scored.Count); i++) hits.Add(scored[i].Value);
            return hits;
        }

        private IEnumerable<string> EnumerateFilesSafe(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                string[] files = new string[0];
                string[] dirs = new string[0];
                try { files = Directory.GetFiles(dir); } catch { }
                try { dirs = Directory.GetDirectories(dir); } catch { }
                foreach (var f in files) yield return f;
                foreach (var d in dirs) stack.Push(d);
            }
        }

        private string RunTts(string text)
        {
            if (text.Length == 0) throw new Exception("没有可配音的文字");
            if (text.Length > 300) text = text.Substring(0, 300);
            string ttsDir = @"E:\AIProjects\小跃视频工作流\个人音色";
            string py = Path.Combine(ttsDir, @".venv\Scripts\python.exe");
            string script = Path.Combine(ttsDir, "synthesize_voice.py");
            if (!File.Exists(py) || !File.Exists(script))
                throw new Exception("本机千问音色脚本没找到：" + script);
            string outDir = Path.Combine(DataDir, "tts");
            Directory.CreateDirectory(outDir);
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmssfff");
            string txt = Path.Combine(outDir, "tts-" + stamp + ".txt");
            string wav = Path.Combine(outDir, "tts-" + stamp + ".wav");
            File.WriteAllText(txt, text, new UTF8Encoding(true));
            var psi = new ProcessStartInfo(py, "\"" + script + "\" \"" + txt + "\" \"" + wav + "\"")
            {
                WorkingDirectory = ttsDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(600000))
                {
                    try { p.Kill(); } catch { }
                    throw new Exception("配音超时（10分钟），文字短一点再试");
                }
                if (p.ExitCode != 0 || !File.Exists(wav))
                {
                    string tail = err.Length > 400 ? err.Substring(err.Length - 400) : err;
                    throw new Exception("配音失败：" + tail);
                }
            }
            byte[] bytes = File.ReadAllBytes(wav);
            if (bytes.Length > 8 * 1024 * 1024) throw new Exception("音频太大，已存本机：" + wav);
            return Convert.ToBase64String(bytes);
        }


        // ===== Computer Use: screenshot -> UIA tree -> DeepSeek plan -> mouse/keyboard loop =====
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, IntPtr extra);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out System.Drawing.Point pt);

        private Dictionary<string, object> PcStatus()
        {
            var vs = SystemInformation.VirtualScreen;
            return new Dictionary<string, object> {
                { "ok", true }, { "state", "已装好" },
                { "detail", "Computer Use：全屏截图 + UI自动化树理解 + DeepSeek规划 + 鼠标键盘执行。DeepSeek当前模型无视觉（实测400），用UI树替代看图；操作日志可见，高风险动作日志明示。" },
                { "screen", vs.X + "," + vs.Y + " " + vs.Width + "x" + vs.Height },
                { "log", ReadData("pc-log.json") }
            };
        }

        private string PcScreenshotB64()
        {
            var vs = SystemInformation.VirtualScreen;
            string dir = Path.Combine(DataDir, "pc-shots");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "shot-" + DateTime.Now.ToString("yyyyMMddHHmmssfff") + ".jpg");
            using (var bmp = new Bitmap(vs.Width, vs.Height))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(vs.X, vs.Y, 0, 0, vs.Size);
                bmp.Save(file, System.Drawing.Imaging.ImageFormat.Jpeg);
            }
            // thumbnail for UI preview
            using (var img = Image.FromFile(file))
            {
                int w = 960; int h = Math.Max(1, img.Height * w / img.Width);
                using (var thumb = new Bitmap(img, w, h))
                using (var ms = new MemoryStream())
                {
                    thumb.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
                    return Convert.ToBase64String(ms.ToArray());
                }
            }
        }

        private void PcLog(string line)
        {
            try
            {
                string f = Path.Combine(DataDir, "pc-log.json");
                var list = new List<object>();
                string old = ReadData("pc-log.json");
                if (!string.IsNullOrEmpty(old)) { var a = json.Deserialize<ArrayList>(old); if (a != null) foreach (var o in a) list.Add(o); }
                list.Add(new Dictionary<string, object> { { "time", DateTime.Now.ToString("HH:mm:ss") }, { "line", line } });
                if (list.Count > 300) list = list.GetRange(list.Count - 300, 300);
                Directory.CreateDirectory(DataDir);
                File.WriteAllText(f, json.Serialize(list.ToArray()), Encoding.UTF8);
            }
            catch { }
        }

        private List<Dictionary<string, object>> PcElements()
        {
            var list = new List<Dictionary<string, object>>();
            try
            {
                var root = AutomationElement.RootElement;
                var wins = root.FindAll(TreeScope.Children, Condition.TrueCondition);
                foreach (AutomationElement win in wins)
                {
                    if (list.Count >= 260) break;
                    AddElement(list, win, "窗口");
                    try
                    {
                        var desc = win.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                        int n = 0;
                        foreach (AutomationElement el in desc)
                        {
                            if (list.Count >= 260 || n++ > 400) break;
                            AddElement(list, el, "");
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        private void AddElement(List<Dictionary<string, object>> list, AutomationElement el, string forceType)
        {
            try
            {
                var r = el.Current.BoundingRectangle;
                if (r.Width <= 2 || r.Height <= 2 || double.IsInfinity(r.X) || double.IsNaN(r.X)) return;
                string name = el.Current.Name ?? "";
                string type = forceType.Length > 0 ? forceType : (el.Current.ControlType != null ? el.Current.ControlType.ProgrammaticName.Replace("ControlType.", "") : "");
                if (name.Length == 0 && type != "窗口" && type != "Edit" && type != "Button" && type != "Document") return;
                try { object vp; if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vp)) { string v = ((ValuePattern)vp).Current.Value; if (!string.IsNullOrEmpty(v)) name = name + " = " + (v.Length > 60 ? v.Substring(0, 60) : v); } } catch { }
                if (name.Length > 140) name = name.Substring(0, 140);
                list.Add(new Dictionary<string, object> {
                    { "i", list.Count }, { "name", name }, { "type", type },
                    { "x", (int)(r.X + r.Width / 2) }, { "y", (int)(r.Y + r.Height / 2) },
                    { "w", (int)r.Width }, { "h", (int)r.Height } });
            }
            catch { }
        }

        private string PcPlan(string task, List<Dictionary<string, object>> elements, string history)
        {
            string key = GetKey();
            if (string.IsNullOrEmpty(key)) throw new Exception("还没填 DeepSeek Key");
            var cfg = ReadConfig();
            string model = cfg.ContainsKey("dsModel") ? Convert.ToString(cfg["dsModel"]) : "deepseek-flash";
            if (model != "deepseek-flash" && model != "deepseek-v4-pro") model = "deepseek-flash";
            var sb = new StringBuilder();
            foreach (var e in elements) sb.AppendLine(e["i"] + " [" + e["type"] + "] " + e["name"] + " @(" + e["x"] + "," + e["y"] + ")");
            string sys = "你是 Windows 电脑操纵 Agent（Computer Use）。每步根据当前界面元素列表决定一个动作，只输出 JSON，不要解释。格式：{\"action\":\"open|click|type|key|wait|done|fail\",\"app\":\"记事本/计算器/画图/资源管理器/浏览器或网址\",\"index\":元素编号,\"x\":0,\"y\":0,\"text\":\"要输入的文字\",\"keys\":\"enter/tab/esc/ctrl+s\",\"reason\":\"一句话\"}。规则：打开应用用 open；点元素优先用 index；输入文字先 click 输入框再 type；任务完成用 done 并在 text 写结果；做不到用 fail 说明。不要重复已做动作。";
            string user = "任务：" + task + "\n已做：" + history + "\n当前界面元素：\n" + sb.ToString();
            var messages = new object[] {
                new Dictionary<string, object> { { "role", "system" }, { "content", sys } },
                new Dictionary<string, object> { { "role", "user" }, { "content", user } } };
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create("https://api.deepseek.com/chat/completions");
            req.Method = "POST"; req.ContentType = "application/json";
            req.Headers["Authorization"] = "Bearer " + key; req.Timeout = 120000;
            var bodyObj = new Dictionary<string, object> { { "model", model }, { "messages", messages }, { "stream", false }, { "temperature", 0.1 } };
            byte[] bytes = Encoding.UTF8.GetBytes(json.Serialize(bodyObj));
            req.ContentLength = bytes.Length;
            using (var s2 = req.GetRequestStream()) s2.Write(bytes, 0, bytes.Length);
            using (var resp = req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                var parsed = json.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                var choices = parsed["choices"] as ArrayList;
                var first = choices[0] as Dictionary<string, object>;
                var message = first["message"] as Dictionary<string, object>;
                return Convert.ToString(message["content"]).Trim();
            }
        }

        private static bool PcDanger(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string[] words = { "发送", "删除", "付款", "支付", "转账", "下单", "确认订单", "提交订单", "注销", "格式化" };
            foreach (var w in words) if (s.Contains(w)) return true;
            return false;
        }

        private Dictionary<string, object> PcRunTask(string task)
        {
            if (string.IsNullOrWhiteSpace(task)) throw new Exception("先说要操纵电脑做什么");
            var log = new List<string>();
            Action<string> add = line => { log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + line); PcLog(line); };
            System.Drawing.Point saved; GetCursorPos(out saved);
            string history = "";
            string result = "";
            add("▶ Computer Use 任务：" + task);
            try
            {
                for (int step = 1; step <= 10; step++)
                {
                    string shot = PcScreenshotB64();
                    var elements = PcElements();
                    add("第" + step + "步：已截图，界面元素 " + elements.Count + " 个，规划中…");
                    string planRaw = PcPlan(task, elements, history);
                    string cleaned = Regex.Replace(planRaw, @"<system-warning>[\s\S]*?</system-warning>", "");
                    Dictionary<string, object> plan = null;
                    foreach (Match mm in Regex.Matches(cleaned, @"\{[^{}]*\}"))
                    {
                        try { var cand = json.Deserialize<Dictionary<string, object>>(mm.Value); if (cand != null && cand.ContainsKey("action")) plan = cand; } catch { }
                    }
                    if (plan == null) { add("规划输出无法解析：" + planRaw); result = "规划失败"; break; }
                    string action = S(plan, "action"); string reason = S(plan, "reason");
                    string text = S(plan, "text"); string app = S(plan, "app");
                    bool danger = PcDanger(reason + text + app);
                    add((danger ? "⚠️高风险动作：" : "") + action + " " + reason);
                    history += step + "." + action + " " + reason + "；";
                    if (action == "done") { result = text.Length > 0 ? text : "完成"; add("✅ " + result); break; }
                    if (action == "fail") { result = "没做成：" + (text.Length > 0 ? text : reason); add("❌ " + result); break; }
                    else if (action == "open")
                    {
                        string exe = app;
                        if (app.Contains("记事本")) exe = "notepad.exe";
                        else if (app.Contains("计算器")) exe = "calc.exe";
                        else if (app.Contains("画图")) exe = "mspaint.exe";
                        else if (app.Contains("资源管理器") || app.Contains("文件夹")) exe = "explorer.exe";
                        else if (app.Contains("浏览器")) exe = "chrome.exe";
                        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                        System.Threading.Thread.Sleep(1600);
                    }
                    else if (action == "click")
                    {
                        int x = 0, y = 0;
                        if (plan.ContainsKey("index") && plan["index"] != null)
                        {
                            int idx = Convert.ToInt32(plan["index"]);
                            if (idx >= 0 && idx < elements.Count) { x = Convert.ToInt32(elements[idx]["x"]); y = Convert.ToInt32(elements[idx]["y"]); add("点击元素 " + idx + "「" + elements[idx]["name"] + "」@(" + x + "," + y + ")"); }
                        }
                        if (x == 0 && plan.ContainsKey("x")) { x = Convert.ToInt32(plan["x"]); y = Convert.ToInt32(plan["y"]); }
                        SetCursorPos(x, y);
                        System.Threading.Thread.Sleep(250);
                        mouse_event(0x0002, 0, 0, 0, IntPtr.Zero);
                        mouse_event(0x0004, 0, 0, 0, IntPtr.Zero);
                        System.Threading.Thread.Sleep(700);
                    }
                    else if (action == "type")
                    {
                        string t = text;
                        try { Clipboard.SetText(t); } catch { try { BeginInvoke(new Action(() => { try { Clipboard.SetText(t); } catch { } })); } catch { } }
                        System.Threading.Thread.Sleep(300);
                        SendKeys.SendWait("^v");
                        System.Threading.Thread.Sleep(600);
                        add("已输入：" + (t.Length > 60 ? t.Substring(0, 60) + "…" : t));
                    }
                    else if (action == "key")
                    {
                        string k = S(plan, "keys").ToLowerInvariant();
                        string sk = k.Replace("enter", "{ENTER}").Replace("tab", "{TAB}").Replace("esc", "{ESC}")
                                     .Replace("ctrl+s", "^s").Replace("ctrl+a", "^a").Replace("ctrl+c", "^c");
                        SendKeys.SendWait(sk);
                        System.Threading.Thread.Sleep(600);
                    }
                    else if (action == "wait") { System.Threading.Thread.Sleep(1500); }
                    else { add("未知动作 " + action); result = "未知动作"; break; }
                    if (step == 10) { result = "步数用完还没确认完成，看日志和截图"; add(result); }
                }
            }
            finally { SetCursorPos(saved.X, saved.Y); }
            string finalShot = "";
            try { finalShot = PcScreenshotB64(); } catch { }
            return new Dictionary<string, object> {
                { "ok", true }, { "result", result },
                { "log", string.Join("\n", log.ToArray()) },
                { "imageB64", finalShot } };
        }

        public Dictionary<string, object> PcRunTaskPublic(string task) { return PcRunTask(task); }

        [STAThread]
        public static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--native-selftest")
            {
                NativeSelfTest.Run(args[1]);
                return;
            }
            if (args.Length >= 2 && args[0] == "--pc-test")
            {
                Application.EnableVisualStyles();
                var f = new HostForm();
                var _h = f.Handle;
                try {
                    var r = f.PcRunTaskPublic(args[1]);
                    File.WriteAllText(Path.Combine(DataDir, "pc-test-result.txt"), Convert.ToString(r["result"]) + "\r\n" + Convert.ToString(r["log"]), Encoding.UTF8);
                } catch (Exception ex) {
                    File.WriteAllText(Path.Combine(DataDir, "pc-test-result.txt"), "ERROR: " + ex.Message, Encoding.UTF8);
                }
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new HostForm());
        }
    }
}


