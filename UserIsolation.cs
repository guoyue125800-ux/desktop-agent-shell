using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PortalAgent
{
    /// <summary>
    /// Immutable snapshot of the current local user workspace.
    /// A session is deliberately a local, non-secret identity record. It never
    /// contains cookies, access tokens or API keys; those must be obtained from
    /// the company SSO/QR login adapter and stored by that adapter.
    /// </summary>
    public sealed class UserWorkspaceSnapshot
    {
        public string GlobalRoot { get; set; }
        public string DataRoot { get; set; }
        public string UserId { get; set; }
        public string DisplayName { get; set; }
        public string Mode { get; set; }
        public bool Authenticated { get; set; }
        public string ProfileDir { get; set; }
        public string SessionsDir { get; set; }
        public string SyncDir { get; set; }
        public string TestsDir { get; set; }
        public string AuditDir { get; set; }
        public string LoginState { get; set; }      // LoginStateMachine code
        public string LoginStateLabel { get; set; } // Chinese label for UI
    }

    /// <summary>
    /// Per-user directory structure.
    ///
    /// Legacy (no native session):
    ///   E:\AppCache\DesktopAgent\**                    (existing single-user data)
    ///
    /// Native session (after company QR/SSO login returns a userId):
    ///   E:\AppCache\DesktopAgent\users\&lt;safeUserId&gt;\
    ///     WebView2\       WebView2 profile + localStorage
    ///     sessions\       conversation/session snapshots
    ///     sync\           per-user sync results
    ///     tests\          per-user expert test records
    ///     audit\          per-user audit trail
    ///
    /// The active workspace is selected once at process start. Switching users
    /// therefore restarts the UI process so no WebView2 profile is shared
    /// between accounts. Logout/revoke removes the session identity so the next
    /// start falls back to the legacy workspace; profile data is never copied
    /// between users.
    /// </summary>
    public static class UserWorkspace
    {
        public const string DefaultGlobalRoot = @"E:\AppCache\DesktopAgent";
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static UserWorkspaceSnapshot _current;

        public static UserWorkspaceSnapshot Current
        {
            get
            {
                if (_current == null) _current = Load(DefaultGlobalRoot);
                return _current;
            }
        }

        public static void Refresh()
        {
            _current = Load(DefaultGlobalRoot);
        }

        public static string SanitizeUserId(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char c in userId.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.') sb.Append(c);
            }
            string s = sb.ToString();
            if (s == "." || s == "..") return "";
            if (s.Length > 80) s = s.Substring(0, 80);
            return s;
        }

        public static string SessionPath(string globalRoot)
        {
            return Path.Combine(globalRoot, "auth-session.json");
        }

        public static UserWorkspaceSnapshot Load(string globalRoot)
        {
            if (string.IsNullOrEmpty(globalRoot)) globalRoot = DefaultGlobalRoot;
            var snap = new UserWorkspaceSnapshot
            {
                GlobalRoot = globalRoot,
                DataRoot = globalRoot,
                UserId = null,
                DisplayName = null,
                Mode = "legacy_single_user",
                Authenticated = false,
                ProfileDir = Path.Combine(globalRoot, "WebView2"),
                SessionsDir = Path.Combine(globalRoot, "sessions"),
                SyncDir = Path.Combine(globalRoot, "sync"),
                TestsDir = Path.Combine(globalRoot, "tests"),
                AuditDir = Path.Combine(globalRoot, "audit"),
                LoginState = LoginStateMachine.BlockedPendingOfficial,
                LoginStateLabel = LoginStateMachine.Label(LoginStateMachine.BlockedPendingOfficial)
            };
            try
            {
                string session = SessionPath(globalRoot);
                if (!File.Exists(session))
                {
                    bool revoked = File.Exists(Path.Combine(globalRoot, "auth-revoked.json"));
                    snap.LoginState = LoginStateMachine.Derive(false, false, revoked, false);
                    snap.LoginStateLabel = LoginStateMachine.Label(snap.LoginState);
                    return snap;
                }
                var d = Json.Deserialize<System.Collections.Generic.Dictionary<string, object>>(File.ReadAllText(session, Encoding.UTF8));
                if (d == null || !d.ContainsKey("userId")) return snap;
                string userId = Convert.ToString(d["userId"]);
                string safe = SanitizeUserId(userId);
                if (string.IsNullOrEmpty(safe)) return snap;
                string userRoot = Path.Combine(Path.Combine(globalRoot, "users"), safe);
                bool expired = false;
                if (d.ContainsKey("expiresAt") && d["expiresAt"] != null)
                {
                    DateTime exp;
                    if (DateTime.TryParse(Convert.ToString(d["expiresAt"]), null,
                        System.Globalization.DateTimeStyles.RoundtripKind, out exp)
                        && exp.ToUniversalTime() < DateTime.UtcNow) expired = true;
                }
                if (expired)
                {
                    snap.LoginState = LoginStateMachine.Expired;
                    snap.LoginStateLabel = LoginStateMachine.Label(LoginStateMachine.Expired);
                    snap.Mode = "expired_session";
                    return snap;
                }
                snap.Authenticated = true;
                snap.LoginState = LoginStateMachine.LoggedInSelf;
                snap.LoginStateLabel = LoginStateMachine.Label(LoginStateMachine.LoggedInSelf);
                snap.UserId = safe;
                snap.DisplayName = d.ContainsKey("displayName") ? Convert.ToString(d["displayName"]) : null;
                snap.Mode = d.ContainsKey("mode") ? Convert.ToString(d["mode"]) : "native_session";
                snap.DataRoot = userRoot;
                snap.ProfileDir = Path.Combine(userRoot, "WebView2");
                snap.SessionsDir = Path.Combine(userRoot, "sessions");
                snap.SyncDir = Path.Combine(userRoot, "sync");
                snap.TestsDir = Path.Combine(userRoot, "tests");
                snap.AuditDir = Path.Combine(userRoot, "audit");
                Directory.CreateDirectory(userRoot);
                Directory.CreateDirectory(snap.ProfileDir);
                Directory.CreateDirectory(snap.SessionsDir);
                Directory.CreateDirectory(snap.SyncDir);
                Directory.CreateDirectory(snap.TestsDir);
                Directory.CreateDirectory(snap.AuditDir);
                return snap;
            }
            catch
            {
                // A malformed session must not fall into another user's data.
                return new UserWorkspaceSnapshot
                {
                    GlobalRoot = globalRoot,
                    DataRoot = globalRoot,
                    UserId = null,
                    DisplayName = null,
                    Mode = "legacy_single_user",
                    Authenticated = false,
                    ProfileDir = Path.Combine(globalRoot, "WebView2"),
                    SessionsDir = Path.Combine(globalRoot, "sessions"),
                    SyncDir = Path.Combine(globalRoot, "sync"),
                    TestsDir = Path.Combine(globalRoot, "tests"),
                    AuditDir = Path.Combine(globalRoot, "audit"),
                    LoginState = LoginStateMachine.BlockedPendingOfficial,
                    LoginStateLabel = LoginStateMachine.Label(LoginStateMachine.BlockedPendingOfficial)
                };
            }
        }

        /// <summary>
        /// Called only by an official company login adapter after the QR/SSO
        /// flow has been verified. The record is identity metadata, not a token.
        /// </summary>
        public static UserWorkspaceSnapshot SetSession(string globalRoot, string userId, string displayName, string mode)
        {
            string safe = SanitizeUserId(userId);
            if (string.IsNullOrEmpty(safe)) throw new Exception("invalid userId");
            Directory.CreateDirectory(globalRoot);
            var d = new System.Collections.Generic.Dictionary<string, object>();
            d["userId"] = safe;
            d["displayName"] = displayName ?? "";
            d["mode"] = mode ?? "native_session";
            d["authenticatedAt"] = DateTime.UtcNow.ToString("o");
            d["sessionVersion"] = 1;
            File.WriteAllText(SessionPath(globalRoot), Json.Serialize(d), Encoding.UTF8);
            return Load(globalRoot);
        }

        /// <summary>
        /// Logout/revoke. Removes the active identity AND, scoped strictly to
        /// that userId directory (users\&lt;safeUserId&gt;\), clears DPAPI
        /// credential/token files (cred\*.dpapi) and the per-user WebView2
        /// profile (cookies/localStorage). Other users' directories are never
        /// touched. With no native session (legacy/blocked state) nothing
        /// else is cleared: the legacy single-user profile and its existing
        /// login state are preserved. A revoke marker records the scope and
        /// counts only -- never any secret value.
        /// </summary>
        public static UserWorkspaceSnapshot Revoke(string globalRoot)
        {
            if (string.IsNullOrEmpty(globalRoot)) globalRoot = DefaultGlobalRoot;
            string previousUser = "";
            int credentialFilesCleared = 0;
            bool webView2ProfileCleared = false;
            string clearScope = "none_no_native_session_legacy_preserved";
            try
            {
                string session = SessionPath(globalRoot);
                if (File.Exists(session))
                {
                    try
                    {
                        var d = Json.Deserialize<System.Collections.Generic.Dictionary<string, object>>(File.ReadAllText(session, Encoding.UTF8));
                        if (d != null && d.ContainsKey("userId")) previousUser = SanitizeUserId(Convert.ToString(d["userId"]));
                    }
                    catch { }
                    File.Delete(session);
                }
                if (!string.IsNullOrEmpty(previousUser))
                {
                    clearScope = "per_user";
                    string userRoot = Path.GetFullPath(Path.Combine(Path.Combine(globalRoot, "users"), previousUser));
                    string usersRoot = Path.GetFullPath(Path.Combine(globalRoot, "users"));
                    // Path guard: only ever clear inside users\<this userId>\.
                    if (userRoot.StartsWith(usersRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        string credDir = Path.Combine(userRoot, "cred");
                        if (Directory.Exists(credDir))
                        {
                            foreach (string f in Directory.GetFiles(credDir))
                            {
                                try { File.Delete(f); credentialFilesCleared++; } catch { }
                            }
                        }
                        string profileDir = Path.Combine(userRoot, "WebView2");
                        if (Directory.Exists(profileDir))
                        {
                            try { Directory.Delete(profileDir, true); webView2ProfileCleared = true; }
                            catch
                            {
                                // Locked files (profile still open): best-effort
                                // per-file clear so cookies do not survive.
                                webView2ProfileCleared = ClearDirectoryBestEffort(profileDir);
                            }
                        }
                        else webView2ProfileCleared = true;
                    }
                }
                var marker = new System.Collections.Generic.Dictionary<string, object>();
                marker["revokedAt"] = DateTime.UtcNow.ToString("o");
                marker["previousUserId"] = previousUser;
                marker["clearScope"] = clearScope;
                marker["credentialFilesCleared"] = credentialFilesCleared;
                marker["webView2ProfileCleared"] = webView2ProfileCleared;
                File.WriteAllText(Path.Combine(globalRoot, "auth-revoked.json"), Json.Serialize(marker), Encoding.UTF8);
            }
            catch { }
            return Load(globalRoot);
        }

        private static bool ClearDirectoryBestEffort(string dir)
        {
            bool allGone = true;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); } catch { allGone = false; }
                }
                foreach (string d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                {
                    try { Directory.Delete(d, false); } catch { }
                }
                try { Directory.Delete(dir, false); } catch { }
            }
            catch { allGone = false; }
            return allGone && !Directory.Exists(dir);
        }
    }
}
