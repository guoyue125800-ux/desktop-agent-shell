using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace PortalAgent
{
    /// <summary>
    /// Non-GUI self test. Never reads config.json, cookies or tokens.
    /// Run: DesktopAgent.exe --native-selftest &lt;logPath&gt;
    /// </summary>
    public static class NativeSelfTest
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static int Run(string logPath)
        {
            var log = new Dictionary<string, object>();
            var tests = new List<Dictionary<string, object>>();
            log["runAt"] = DateTime.UtcNow.ToString("o");
            log["test"] = "native-gateway-and-user-isolation";
            log["configRead"] = false;
            log["secretsRead"] = false;
            log["offscreenWebViewUsed"] = false;
            try
            {
                var gw = new UnavailableCompanyGateway();
                var st = gw.GetStatusAsync("selftest").Result;
                bool statusOk = st != null && st.Ok && st.Data != null && st.Data.Providers != null && st.Data.Providers.Count >= 4;
                tests.Add(Test("gateway_status", statusOk, st != null ? st.Code + "/" + (st.Data != null ? st.Data.ContractVersion : "") : "null"));

                var models = gw.ListModelsAsync("selftest").Result;
                tests.Add(Test("models_fail_closed", models != null && !models.Ok && models.Code == "BLOCKED_PENDING_OFFICIAL", models != null ? models.Code : "null"));

                var experts = gw.ListExpertsAsync("selftest").Result;
                tests.Add(Test("experts_fail_closed", experts != null && !experts.Ok && experts.Code == "BLOCKED_PENDING_OFFICIAL", experts != null ? experts.Code : "null"));

                var detail = gw.GetExpertAsync("selftest", "").Result;
                tests.Add(Test("expert_detail_no_id", detail != null && !detail.Ok && detail.Code == "BLOCKED_PENDING_OFFICIAL", detail != null ? detail.Code : "null"));

                var chat = gw.ChatAsync("selftest", new ChatRequest { ExpertId = "", ModelId = "", Prompt = "selftest", Stream = true, ToolsEnabled = true }, null).Result;
                tests.Add(Test("chat_fail_closed", chat != null && !chat.Ok && chat.Code == "BLOCKED_PENDING_OFFICIAL", chat != null ? chat.Code : "null"));

                var tool = gw.InvokeToolAsync("selftest", new ToolCallRequest { ToolCallId = "tc1", ToolId = "portal.space.kb_search_files", ArgumentsJson = "{}" }).Result;
                tests.Add(Test("tool_fail_closed", tool != null && !tool.Ok && tool.Code == "BLOCKED_PENDING_OFFICIAL", tool != null ? tool.Code : "null"));

                var recNoId = gw.TestExpertAsync("selftest", new ExpertTestRequest { ExpertName = "selftest-expert", Question = "hello", SummonPrefill = "【selftest-expert】" }).Result;
                bool recNoIdOk = recNoId != null && recNoId.Data != null
                    && recNoId.Data.IdentityStatus == "pending"
                    && recNoId.Data.Verdict == "BLOCKED_NO_ID"
                    && recNoId.Data.SummonPrefill == "【selftest-expert】"
                    && string.IsNullOrEmpty(recNoId.Data.ActualReply)
                    && recNoId.Data.WebJumped == null;
                tests.Add(Test("test_no_id_is_blocked_not_pass", recNoIdOk,
                    recNoId != null && recNoId.Data != null ? recNoId.Data.Verdict : "null"));

                var recWithId = gw.TestExpertAsync("selftest", new ExpertTestRequest { ExpertId = "official-id-not-configured", ExpertName = "selftest-expert", Question = "hello" }).Result;
                bool recWithIdOk = recWithId != null && recWithId.Data != null
                    && recWithId.Data.IdentityStatus == "confirmed"
                    && recWithId.Data.Verdict == "BLOCKED_PENDING_OFFICIAL";
                tests.Add(Test("test_with_id_blocked_pending_official", recWithIdOk,
                    recWithId != null && recWithId.Data != null ? recWithId.Data.Verdict : "null"));

                // Per-user directory isolation, using a temporary root under the log directory.
                string root = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(logPath)), "native-selftest-data");
                if (Directory.Exists(root)) Directory.Delete(root, true);
                Directory.CreateDirectory(root);
                var legacy = UserWorkspace.Load(root);
                tests.Add(Test("legacy_root_when_no_session", !legacy.Authenticated && legacy.DataRoot == root, legacy.Mode));

                var a = UserWorkspace.SetSession(root, "selftest-user-a", "A", "selftest");
                var b = UserWorkspace.SetSession(root, "selftest-user-b", "B", "selftest");
                bool dirsOk = a.Authenticated && b.Authenticated
                    && a.DataRoot != b.DataRoot
                    && Directory.Exists(a.ProfileDir) && Directory.Exists(b.ProfileDir)
                    && Directory.Exists(a.SessionsDir) && Directory.Exists(a.SyncDir)
                    && Directory.Exists(a.TestsDir) && Directory.Exists(a.AuditDir);
                tests.Add(Test("per_user_directories", dirsOk, a.DataRoot + " | " + b.DataRoot));

                File.WriteAllText(Path.Combine(a.SyncDir, "marker.txt"), "A", Encoding.UTF8);
                File.WriteAllText(Path.Combine(b.SyncDir, "marker.txt"), "B", Encoding.UTF8);
                string am = File.ReadAllText(Path.Combine(a.SyncDir, "marker.txt"), Encoding.UTF8);
                string bm = File.ReadAllText(Path.Combine(b.SyncDir, "marker.txt"), Encoding.UTF8);
                tests.Add(Test("no_cross_user_files", am == "A" && bm == "B" && a.SyncDir != b.SyncDir, a.SyncDir + " != " + b.SyncDir));

                string sessionText = File.ReadAllText(UserWorkspace.SessionPath(root), Encoding.UTF8);
                bool noSecret = sessionText.IndexOf("token", StringComparison.OrdinalIgnoreCase) < 0
                    && sessionText.IndexOf("cookie", StringComparison.OrdinalIgnoreCase) < 0
                    && sessionText.IndexOf("secret", StringComparison.OrdinalIgnoreCase) < 0;
                tests.Add(Test("session_file_is_identity_only", noSecret, sessionText.Substring(0, Math.Min(160, sessionText.Length))));

                var revoked = UserWorkspace.Revoke(root);
                bool revokeOk = !revoked.Authenticated && !File.Exists(UserWorkspace.SessionPath(root));
                tests.Add(Test("logout_revoke_session", revokeOk, revoked.Mode));

                // ---- P0: login state machine ----
                bool smOk = !LoginStateMachine.CanTransition(LoginStateMachine.BlockedPendingOfficial, LoginStateMachine.Scanning, false)
                    && !LoginStateMachine.CanTransition(LoginStateMachine.NotLoggedIn, LoginStateMachine.LoggedInSelf, false)
                    && LoginStateMachine.CanTransition(LoginStateMachine.NotLoggedIn, LoginStateMachine.Scanning, true)
                    && LoginStateMachine.CanTransition(LoginStateMachine.Scanning, LoginStateMachine.LoggedInSelf, true)
                    && LoginStateMachine.CanTransition(LoginStateMachine.LoggedInSelf, LoginStateMachine.Expired, false)
                    && LoginStateMachine.Derive(false, false, false, false) == LoginStateMachine.BlockedPendingOfficial
                    && LoginStateMachine.Derive(false, false, true, false) == LoginStateMachine.LoggedOut
                    && LoginStateMachine.Derive(true, true, false, false) == LoginStateMachine.Expired;
                tests.Add(Test("login_state_machine", smOk, LoginStateMachine.Label(LoginStateMachine.BlockedPendingOfficial)));

                // ---- P0: DPAPI credential store (temp root, dummy value only) ----
                var store = new DpapiCredentialStore(root);
                store.Save("selftest-user-a", "official-ticket", "dummy-selftest-value");
                string credPath = Path.Combine(root, "users", "selftest-user-a", "cred", "official-ticket.dpapi");
                string credOnDisk = File.Exists(credPath) ? Encoding.UTF8.GetString(File.ReadAllBytes(credPath)) : "";
                bool credOk = store.Exists("selftest-user-a", "official-ticket")
                    && store.Load("selftest-user-a", "official-ticket") == "dummy-selftest-value"
                    && credOnDisk.IndexOf("dummy-selftest-value") < 0
                    && !store.Exists("selftest-user-b", "official-ticket");
                store.Delete("selftest-user-a", "official-ticket");
                credOk = credOk && !store.Exists("selftest-user-a", "official-ticket");
                tests.Add(Test("dpapi_credential_store_no_plaintext", credOk, credPath));

                // ---- P0 recheck: revoke clears only that userId ----
                // Temp root only; never touches the real legacy profile.
                string root2 = root + "-revoke";
                if (Directory.Exists(root2)) Directory.Delete(root2, true);
                Directory.CreateDirectory(root2);
                var store2 = new DpapiCredentialStore(root2);
                store2.Save("selftest-user-a", "official-ticket", "dummy-a");
                store2.Save("selftest-user-b", "official-ticket", "dummy-b");
                string cookieA = Path.Combine(root2, "users", "selftest-user-a", "WebView2", "EBWebView", "Default", "Network", "Cookies");
                string cookieB = Path.Combine(root2, "users", "selftest-user-b", "WebView2", "EBWebView", "Default", "Network", "Cookies");
                string cookieLegacy = Path.Combine(root2, "WebView2", "EBWebView", "Default", "Network", "Cookies");
                foreach (string cf in new string[] { cookieA, cookieB, cookieLegacy })
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cf));
                    File.WriteAllText(cf, "dummy-cookie-file", Encoding.UTF8);
                }
                UserWorkspace.SetSession(root2, "selftest-user-a", "A", "selftest");
                var revoked2 = UserWorkspace.Revoke(root2);
                bool revokeClearOk = !revoked2.Authenticated
                    && !File.Exists(UserWorkspace.SessionPath(root2))
                    && !store2.Exists("selftest-user-a", "official-ticket")
                    && !File.Exists(cookieA)
                    && !Directory.Exists(Path.Combine(root2, "users", "selftest-user-a", "WebView2"))
                    && store2.Exists("selftest-user-b", "official-ticket")
                    && File.Exists(cookieB)
                    && File.Exists(cookieLegacy)
                    && File.Exists(Path.Combine(root2, "auth-revoked.json"));
                // Second revoke with no native session must preserve legacy.
                UserWorkspace.Revoke(root2);
                revokeClearOk = revokeClearOk && File.Exists(cookieLegacy) && File.Exists(cookieB);
                tests.Add(Test("logout_revoke_clears_user_credentials_and_webview2_only", revokeClearOk,
                    "aCredGone=" + !store2.Exists("selftest-user-a", "official-ticket")
                    + " aCookieGone=" + !File.Exists(cookieA)
                    + " bKept=" + (store2.Exists("selftest-user-b", "official-ticket") && File.Exists(cookieB))
                    + " legacyKept=" + File.Exists(cookieLegacy)));

                // ---- P0: verdict judge gates ----
                var kw = new List<string> { "房源", "客户" };
                var jNoId = ExpertVerdictJudge.Judge("", "【x】", "房源客户清单", false, null, kw);
                var jEXTERNAL_BLOCKED = ExpertVerdictJudge.Judge("id1", "【x】", null, null, "EXTERNAL_BLOCKED", kw);
                var jGeneric = ExpertVerdictJudge.Judge("id1", "【x】", "收到，你好，我是AI助手", false, null, kw);
                var jIrrel = ExpertVerdictJudge.Judge("id1", "【x】", new string('天', 90), false, null, kw);
                string good = "房源盘点清单：1. 先核客户预算与带看记录；2. 给出话术示例和跟进方案表格，"
                    + "逐套房源标注客户匹配理由、价格区间、带看时间与下一步动作，确保交付物可直接使用并复盘。";
                var jPass = ExpertVerdictJudge.Judge("id1", "【x】", good, false, null, kw);
                var jWeb = ExpertVerdictJudge.Judge("id1", "【x】", good, true, null, kw);
                var jShort = ExpertVerdictJudge.Judge("id1", "【x】", "房源客户", false, null, kw);
                bool judgeOk = jNoId.Verdict == "BLOCKED_NO_ID" && jEXTERNAL_BLOCKED.Verdict == "BLOCKED_EXTERNAL_BLOCKED"
                    && jGeneric.Verdict == "FAIL_GENERIC" && jIrrel.Verdict == "FAIL_IRRELEVANT"
                    && jPass.Verdict == "PASS" && jPass.Score >= ExpertVerdictJudge.PassThreshold
                    && jWeb.Verdict == "FAIL_WEB_JUMPED" && jShort.Verdict != "PASS";
                tests.Add(Test("expert_verdict_judge_gates", judgeOk,
                    jNoId.Verdict + "/" + jEXTERNAL_BLOCKED.Verdict + "/" + jGeneric.Verdict + "/" + jIrrel.Verdict + "/" + jPass.Verdict + "(" + jPass.Score + ")/" + jWeb.Verdict + "/" + jShort.Verdict));

                // Negative: long generic reply + keyword/deliverable stuffing
                // reaches score 80 on points, must still FAIL_GENERIC (hard gate).
                string genericLong = "您好，收到，我是AI助手，我可以帮助你。房源 客户 清单 步骤 话术 方案 表格 示例。";
                for (int i = 0; i < 6; i++) genericLong += "有什么可以帮您的请提供更多信息我们会尽快处理。";
                var jGenericLong = ExpertVerdictJudge.Judge("id1", "【x】", genericLong, false, null, kw);
                tests.Add(Test("verdict_generic_long_keyword_stuffing_never_pass",
                    jGenericLong.Verdict == "FAIL_GENERIC" && jGenericLong.Score >= ExpertVerdictJudge.PassThreshold,
                    jGenericLong.Verdict + "(" + jGenericLong.Score + ",len=" + genericLong.Length + ")"));

                // Negative: pure keyword stuffing, no generic phrase.
                string stuffing = "";
                for (int i = 0; i < 20; i++) stuffing += "房源客户清单步骤话术方案";
                var jStuffing = ExpertVerdictJudge.Judge("id1", "【x】", stuffing, false, null, kw);
                tests.Add(Test("verdict_keyword_stuffing_never_pass",
                    jStuffing.Verdict == "FAIL_KEYWORD_STUFFING" && jStuffing.Score >= ExpertVerdictJudge.PassThreshold,
                    jStuffing.Verdict + "(" + jStuffing.Score + ",len=" + stuffing.Length + ")"));

                var passRecs = new List<ExpertTestRecord> {
                    new ExpertTestRecord { Verdict = "PASS", ExpertId = "id1", ActualReply = good, WebJumped = false },
                    new ExpertTestRecord { Verdict = "PASS", ExpertId = "", ActualReply = good, WebJumped = false },
                    new ExpertTestRecord { Verdict = "BLOCKED_NO_ID", ExpertId = null, ActualReply = null, WebJumped = null }
                };
                tests.Add(Test("real_pass_count_evidence_only", ExpertVerdictJudge.CountRealPass(passRecs) == 1,
                    "count=" + ExpertVerdictJudge.CountRealPass(passRecs)));

                bool all = true;
                foreach (var t in tests) if (!(bool)t["passed"]) all = false;
                log["tests"] = tests;
                log["overall"] = all;
                log["userIdOnLegacyRoot"] = UserWorkspace.Current.UserId;
                log["currentMode"] = UserWorkspace.Current.Mode;
                log["providerStatus"] = st != null && st.Data != null ? st.Data.Providers : null;
            }
            catch (Exception ex)
            {
                log["exception"] = ex.ToString();
                log["overall"] = false;
            }

            try
            {
                string dir = Path.GetDirectoryName(Path.GetFullPath(logPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(logPath, Json.Serialize(log), Encoding.UTF8);
            }
            catch { }
            return (log.ContainsKey("overall") && (bool)log["overall"]) ? 0 : 1;
        }

        private static Dictionary<string, object> Test(string name, bool passed, string detail)
        {
            var d = new Dictionary<string, object>();
            d["name"] = name;
            d["passed"] = passed;
            d["detail"] = detail ?? "";
            return d;
        }
    }
}
