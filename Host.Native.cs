using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PortalAgent
{
    public partial class HostForm
    {
        // ===== Native company gateway surface (replaces offscreen Desktop Agent web driving) =====
        private string NativeUserId()
        {
            return UserWorkspace.Current.UserId ?? "";
        }

        private void NativeStatus(string id)
        {
            Task.Run(() =>
            {
                try
                {
                    var ws = UserWorkspace.Current;
                    var r = CompanyGatewayProvider.Current.GetStatusAsync(ws.UserId ?? "").Result;
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = r.Ok;
                    resp["code"] = r.Code;
                    resp["message"] = r.Message;
                    resp["status"] = r.Data;
                    var providers = new ArrayList();
                    if (r.Data != null && r.Data.Providers != null)
                    {
                        foreach (var pr in r.Data.Providers)
                            providers.Add(new Dictionary<string, object> { { "name", pr.Name }, { "state", pr.State }, { "detail", pr.Detail } });
                    }
                    resp["providers"] = providers;
                    resp["auth"] = new Dictionary<string, object> {
                        { "authenticated", ws.Authenticated },
                        { "userId", ws.UserId },
                        { "displayName", ws.DisplayName },
                        { "mode", ws.Mode },
                        { "dataRoot", ws.DataRoot },
                        { "nativeQr", "blocked_pending_official" },
                        { "loginState", ws.LoginState },
                        { "loginStateLabel", ws.LoginStateLabel },
                        { "credentialStore", "DPAPI(CurrentUser) users\\<userId>\\cred\\*.dpapi；不明文、不进config.json" }
                    };
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message }, { "code", "NATIVE_STATUS_ERROR" } }))); }
            });
        }

        private void NativeExpertsList(string id)
        {
            Task.Run(() =>
            {
                try
                {
                    var r = CompanyGatewayProvider.Current.ListExpertsAsync(NativeUserId()).Result;
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = r.Ok;
                    resp["code"] = r.Code;
                    resp["error"] = r.Message;
                    resp["status"] = r.State;
                    resp["syncedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    resp["experts"] = r.Data ?? new List<ExpertSummary>();
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message }, { "code", "NATIVE_EXPERTS_ERROR" }, { "experts", new object[0] } }))); }
            });
        }

        private void NativeChatCommon(string id, string expertId, string model, string prompt)
        {
            Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var req = new ChatRequest
                    {
                        ExpertId = expertId ?? "",
                        ModelId = model ?? "",
                        Prompt = prompt ?? "",
                        Stream = true,
                        ToolsEnabled = true,
                        SessionId = "desktop-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
                    };
                    var r = CompanyGatewayProvider.Current.ChatAsync(NativeUserId(), req, delegate(ChatDelta d)
                    {
                        if (d != null && !string.IsNullOrEmpty(d.Text))
                        {
                            try { BeginInvoke(new Action(() => StreamChunk(id, d.Text))); } catch { }
                        }
                    }).Result;
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = r.Ok;
                    resp["code"] = r.Code;
                    resp["elapsedMs"] = sw.ElapsedMilliseconds;
                    if (r.Ok && r.Data != null)
                    {
                        resp["text"] = r.Data.Text ?? "";
                        resp["finishReason"] = r.Data.FinishReason ?? "";
                        resp["traceId"] = r.Data.TraceId ?? "";
                    }
                    else
                    {
                        resp["error"] = r.Message ?? "外部接口未接通";
                        resp["status"] = r.State;
                    }
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> {
                        { "ok", false }, { "code", "NATIVE_CHAT_ERROR" }, { "error", ex.Message },
                        { "elapsedMs", sw.ElapsedMilliseconds }
                    })));
                }
            });
        }

        private void NativeExpertChat(string id, string expert, string prompt)
        {
            NativeChatCommon(id, "", "", BuildExpertPrompt(expert, prompt));
        }

        private void NativeCompanyChat(string id, string prompt, string model)
        {
            NativeChatCommon(id, "", model, prompt);
        }

        private string BuildExpertPrompt(string expert, string prompt)
        {
            // The native gateway takes the expert identifier; this legacy UI
            // still sends a display name. Keep it as context only and never
            // turn a name into an expertId.
            if (string.IsNullOrEmpty(expert)) return prompt ?? "";
            return "目标专家（展示名，非官方ID）：" + expert + "\n用户问题：" + (prompt ?? "");
        }

        private static Dictionary<string, object> ExpertTestRecordToDictionary(ExpertTestRecord rec)
        {
            if (rec == null) return null;
            var d = new Dictionary<string, object>();
            d["recordVersion"] = rec.RecordVersion;
            d["recordId"] = rec.RecordId;
            d["expertId"] = rec.ExpertId;
            d["expertName"] = rec.ExpertName;
            d["identityStatus"] = rec.IdentityStatus;
            d["source"] = rec.Source;
            d["summonPrefill"] = rec.SummonPrefill;
            d["actualReply"] = rec.ActualReply;
            d["webJumped"] = rec.WebJumped.HasValue ? (object)rec.WebJumped.Value : null;
            d["verdict"] = rec.Verdict;
            d["reason"] = rec.Reason;
            d["failureCode"] = rec.FailureCode;
            d["evidenceLevel"] = rec.EvidenceLevel;
            d["toolCallId"] = rec.ToolCallId;
            d["sourceIds"] = rec.SourceIds ?? new List<string>();
            d["startedAt"] = rec.StartedAt;
            d["finishedAt"] = rec.FinishedAt;
            d["score"] = rec.Score;
            d["keywordHits"] = rec.KeywordHits;
            d["hasDeliverable"] = rec.HasDeliverable;
            return d;
        }

        private void NativeTestExpert(string id, string expertId, string expertName, string prefill)
        {
            Task.Run(() =>
            {
                try
                {
                    var req = new ExpertTestRequest
                    {
                        ExpertId = expertId,
                        ExpertName = expertName,
                        SummonPrefill = prefill,
                        Question = "原生接口试验：请执行该专家最小能力并返回来源/工具证据。",
                        SessionId = "test-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
                    };
                    var r = CompanyGatewayProvider.Current.TestExpertAsync(NativeUserId(), req).Result;
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = false; // native test must never be reported as pass without full evidence
                    resp["code"] = r.Code;
                    resp["error"] = r.Message;
                    resp["record"] = ExpertTestRecordToDictionary(r.Data);
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message }, { "code", "NATIVE_TEST_ERROR" } }))); }
            });
        }

        private void NativeTestExpertsBatch(string id, ArrayList experts)
        {
            Task.Run(() =>
            {
                var records = new ArrayList();
                try
                {
                    if (experts != null)
                    {
                        foreach (object o in experts)
                        {
                            string name = "";
                            string expertId = "";
                            string prefill = "";
                            var d = o as Dictionary<string, object>;
                            if (d != null)
                            {
                                name = d.ContainsKey("name") ? Convert.ToString(d["name"]) : "";
                                expertId = d.ContainsKey("expertId") ? Convert.ToString(d["expertId"]) : "";
                                prefill = d.ContainsKey("prefill") ? Convert.ToString(d["prefill"]) : "";
                            }
                            else { name = Convert.ToString(o); prefill = "【" + name + "】"; }
                            var req = new ExpertTestRequest
                            {
                                ExpertId = expertId,
                                ExpertName = name,
                                SummonPrefill = prefill,
                                Question = "原生接口试验：请执行该专家最小能力并返回来源/工具证据。",
                                SessionId = "test-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff")
                            };
                            var r = CompanyGatewayProvider.Current.TestExpertAsync(NativeUserId(), req).Result;
                            if (r != null && r.Data != null) records.Add(ExpertTestRecordToDictionary(r.Data));
                        }
                    }
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = false;
                    resp["code"] = "BLOCKED_PENDING_OFFICIAL";
                    resp["error"] = "原生外部接口未接通；以下均为阻塞记录，不是通过。";
                    resp["results"] = records;
                    resp["count"] = records.Count;
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex)
                {
                    BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> {
                        { "ok", false }, { "code", "NATIVE_BATCH_ERROR" }, { "error", ex.Message }, { "results", records }
                    })));
                }
            });
        }

        private void NativeSyncPage(string id, string page)
        {
            var resp = new Dictionary<string, object>();
            resp["ok"] = false;
            resp["code"] = "BLOCKED_PENDING_OFFICIAL";
            resp["error"] = "Desktop Agent 官方页面/资产同步接口未接通；没有调用离屏网页，原有缓存保持不变。(" + (page ?? "") + ")";
            resp["status"] = "pending_official";
            Reply(id, resp);
        }

        private void NativeLoginStart(string id, string provider)
        {
            Task.Run(() =>
            {
                try
                {
                    var r = CompanyGatewayProvider.Current.StartLoginAsync(provider ?? "imConnector").Result;
                    var resp = new Dictionary<string, object>();
                    resp["ok"] = r.Ok;
                    resp["code"] = r.Code;
                    resp["error"] = r.Message;
                    resp["login"] = r.Data;
                    BeginInvoke(new Action(() => Reply(id, resp)));
                }
                catch (Exception ex) { BeginInvoke(new Action(() => Reply(id, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message }, { "code", "NATIVE_LOGIN_ERROR" } }))); }
            });
        }
    }
}
