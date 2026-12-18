// P0Core.cs — 本地 P0 冻结主线核心（2026-12-15）
// 只做本地能落地的：登录状态机、凭据存储抽象、专家试验真判定门。
// 不含任何密钥/token/cookie 处理逻辑的读取；不抓包、不逆向、不借号、不伪造标识。
// 官方接口未开通前，公司专家/模型一律 BLOCKED，真实通过计数必须为 0。
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PortalAgent
{
    // ===== 1) 登录状态机 =====
    // 明确状态（界面如实显示，不冒充）：
    //   not_logged_in            未登录
    //   scanning                 扫码中（仅官方适配器返回二维码/设备码后才可进入）
    //   logged_in_self           已登录本人（官方适配器验证通过并返回 userId）
    //   expired                  过期（会话 expiresAt 已过）
    //   logged_out               退出（已清本地身份指针）
    //   blocked_pending_official 阻塞待官方（原生扫码接口未提供，当前真实状态）
    public static class LoginStateMachine
    {
        public const string NotLoggedIn = "not_logged_in";
        public const string Scanning = "scanning";
        public const string LoggedInSelf = "logged_in_self";
        public const string Expired = "expired";
        public const string LoggedOut = "logged_out";
        public const string BlockedPendingOfficial = "blocked_pending_official";

        public static string Label(string state)
        {
            if (state == NotLoggedIn) return "未登录";
            if (state == Scanning) return "扫码中";
            if (state == LoggedInSelf) return "已登录本人";
            if (state == Expired) return "登录已过期";
            if (state == LoggedOut) return "已退出";
            if (state == BlockedPendingOfficial) return "阻塞待官方（原生扫码接口未提供）";
            return "未知状态";
        }

        // 合法迁移表。没有官方适配器时，任何状态都不能迁到 scanning / logged_in_self，
        // 只能停在 blocked_pending_official，防止界面冒充扫码或已登录。
        public static bool CanTransition(string from, string to, bool officialAdapterAvailable)
        {
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to)) return false;
            if (from == to) return true;
            if (to == BlockedPendingOfficial) return true;               // 随时可如实降级为阻塞
            if (to == LoggedOut) return from == LoggedInSelf || from == Expired || from == Scanning;
            if (to == NotLoggedIn) return from == LoggedOut || from == Expired || from == BlockedPendingOfficial;
            if (to == Expired) return from == LoggedInSelf;
            if (!officialAdapterAvailable) return false;                 // 以下两步必须有官方接口
            if (to == Scanning) return from == NotLoggedIn || from == Expired || from == LoggedOut || from == BlockedPendingOfficial;
            if (to == LoggedInSelf) return from == Scanning;
            return false;
        }

        // 由本地身份指针推导当前状态。officialAdapterAvailable=false 时，
        // 无会话一律报 blocked_pending_official（未登录且无官方扫码通道），不报假登录。
        public static string Derive(bool hasSession, bool expired, bool revoked, bool officialAdapterAvailable)
        {
            if (hasSession && expired) return Expired;
            if (hasSession) return LoggedInSelf;
            if (revoked) return LoggedOut;
            if (!officialAdapterAvailable) return BlockedPendingOfficial;
            return NotLoggedIn;
        }
    }

    // ===== 2) 凭据存储抽象 =====
    // 规则：凭据只经此抽象存取；实现必须加密（DPAPI 当前用户），绝不明文落盘，
    // 绝不写进 config.json / 日志 / 代码。官方适配器到位后把票据存到这里，
    // 退出时 Delete 清除。当前无官方票据，本抽象只被自测验证，不存放真实公司凭据。
    public interface ICredentialStore
    {
        void Save(string userId, string name, string secret);
        string Load(string userId, string name);   // 不存在返回 null
        void Delete(string userId, string name);
        bool Exists(string userId, string name);
    }

    public sealed class DpapiCredentialStore : ICredentialStore
    {
        private readonly string _globalRoot;
        public DpapiCredentialStore(string globalRoot)
        {
            _globalRoot = string.IsNullOrEmpty(globalRoot) ? UserWorkspace.DefaultGlobalRoot : globalRoot;
        }

        private string PathFor(string userId, string name)
        {
            string safeUser = UserWorkspace.SanitizeUserId(userId);
            if (string.IsNullOrEmpty(safeUser)) throw new Exception("invalid userId for credential store");
            string safeName = UserWorkspace.SanitizeUserId(name);
            if (string.IsNullOrEmpty(safeName)) throw new Exception("invalid credential name");
            // 与账号隔离同主线：users\<userId>\cred\<name>.dpapi
            return Path.Combine(_globalRoot, "users", safeUser, "cred", safeName + ".dpapi");
        }

        public void Save(string userId, string name, string secret)
        {
            if (secret == null) throw new Exception("secret is null");
            string p = PathFor(userId, name);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            byte[] plain = Encoding.UTF8.GetBytes(secret);
            byte[] cipher = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(p, cipher);
        }

        public string Load(string userId, string name)
        {
            string p = PathFor(userId, name);
            if (!File.Exists(p)) return null;
            byte[] cipher = File.ReadAllBytes(p);
            byte[] plain = ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }

        public void Delete(string userId, string name)
        {
            string p = PathFor(userId, name);
            if (File.Exists(p)) File.Delete(p);
        }

        public bool Exists(string userId, string name)
        {
            return File.Exists(PathFor(userId, name));
        }
    }

    // ===== 3) 专家试验真判定门 =====
    // 判定口径（写死，界面与自测共用）：
    //   无 expertId                       -> BLOCKED_NO_ID（identityStatus=pending，不按名称合并）
    //   错误码含 EXTERNAL_BLOCKED                    -> BLOCKED_EXTERNAL_BLOCKED（external-data-cli 合规通道未开通，不硬绕）
    //   官方接口未接通/未执行             -> BLOCKED_PENDING_OFFICIAL
    //   弹了网页（webJumped=true）        -> FAIL_WEB_JUMPED（不是 Agent 内原生调用）
    //   通用回复（收到/你好/我是AI助手等）-> FAIL_GENERIC（硬门，优先于分数，长回复/堆关键词也不放行）
    //   关键词堆砌（剔除关键词与交付物标记后实质残文<40字）-> FAIL_KEYWORD_STUFFING（硬门）
    //   业务关键词 0 命中                 -> FAIL_IRRELEVANT（答非所问）
    //   其余按评分门槛：长度封顶 20 分（回复>=80字 20 分，40-79字 10 分，<40字 0 分；长度永不凑分）
    //                  + 业务关键词 30 分（命中>=2 个满分，1 个 15 分）
    //                  + 交付物例子 30 分（出现清单/步骤/表格/话术/方案/示例等交付物标记）
    //   PASS 必须同时满足：有 expertId、召唤预填原文非空、实际回复非空、
    //   webJumped=false、总分>=80、关键词命中>=2、有交付物、长度>=80字。任何一项缺失都不是 PASS。
    //   “回复非空/长度>=N”永远不单独构成通过。
    public sealed class ExpertVerdict
    {
        public string Verdict { get; set; }
        public string Reason { get; set; }
        public int Score { get; set; }
        public int KeywordHits { get; set; }
        public bool HasDeliverable { get; set; }
    }

    public static class ExpertVerdictJudge
    {
        public const int PassThreshold = 80;
        public const int SubstantiveMinChars = 80;

        private static readonly string[] GenericPhrases = new string[]
        {
            "收到", "你好", "您好", "我是ai助手", "我是 ai 助手", "作为ai", "作为 ai",
            "无法回答", "不能回答", "请提供更多信息", "请补充信息", "我可以帮助你",
            "有什么可以帮", "测试成功", "连接正常", "在的"
        };

        private static readonly string[] DeliverableMarkers = new string[]
        {
            "清单", "步骤", "表格", "话术", "方案", "示例", "例子", "模板", "报告",
            "1.", "1、", "一、", "第一步", "|", "：\n", ":\n"
        };

        public static ExpertVerdict Judge(string expertId, string summonPrefill, string actualReply,
            bool? webJumped, string errorCode, IEnumerable<string> businessKeywords)
        {
            var v = new ExpertVerdict { Verdict = "BLOCKED_PENDING_OFFICIAL", Reason = "", Score = 0 };
            if (string.IsNullOrEmpty(expertId))
            {
                v.Verdict = "BLOCKED_NO_ID";
                v.Reason = "无稳定 expertId（identityStatus=pending），不按名称合并/调用";
                return v;
            }
            if (!string.IsNullOrEmpty(errorCode) && errorCode.IndexOf("EXTERNAL_BLOCKED") >= 0)
            {
                v.Verdict = "BLOCKED_EXTERNAL_BLOCKED";
                v.Reason = "数据接口 EXTERNAL_BLOCKED，待合规通道，不硬绕";
                return v;
            }
            if (string.IsNullOrEmpty(actualReply))
            {
                v.Verdict = "BLOCKED_PENDING_OFFICIAL";
                v.Reason = "无实际回复（官方接口未接通或未执行），不判通过";
                return v;
            }
            if (webJumped.HasValue && webJumped.Value)
            {
                v.Verdict = "FAIL_WEB_JUMPED";
                v.Reason = "弹了网页，不是 Agent 内原生调用";
                return v;
            }
            if (string.IsNullOrEmpty(summonPrefill))
            {
                v.Verdict = "FAIL_NO_PREFILL";
                v.Reason = "缺召唤预填原文，证据不完整，不判通过";
                return v;
            }
            if (!webJumped.HasValue)
            {
                v.Verdict = "FAIL_NO_EVIDENCE";
                v.Reason = "未记录是否弹网页，证据不完整，不判通过";
                return v;
            }

            string reply = actualReply.Trim();
            string lower = reply.ToLowerInvariant();
            int hits = 0;
            if (businessKeywords != null)
            {
                foreach (string kw in businessKeywords)
                {
                    if (!string.IsNullOrEmpty(kw) && reply.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) hits++;
                }
            }
            v.KeywordHits = hits;

            bool deliverable = false;
            foreach (string m in DeliverableMarkers) if (reply.IndexOf(m) >= 0) { deliverable = true; break; }
            v.HasDeliverable = deliverable;

            // Length is capped at 20: a long reply can never buy its way to PASS.
            int score = 0;
            if (reply.Length >= SubstantiveMinChars) score += 20;
            else if (reply.Length >= 40) score += 10;
            if (hits >= 2) score += 30; else if (hits == 1) score += 15;
            if (deliverable) score += 30;
            v.Score = score;

            // Hard gate 1: generic reply fails first, whatever the score.
            bool generic = false;
            foreach (string g in GenericPhrases) if (lower.IndexOf(g) >= 0) { generic = true; break; }
            if (generic)
            {
                v.Verdict = "FAIL_GENERIC";
                v.Reason = "通用回复（score=" + score + "），无实质业务交付；通用判定优先于分数";
                return v;
            }
            // Hard gate 2: keyword stuffing. Strip business keywords and
            // deliverable markers; what remains must still be substantive.
            string residual = reply;
            if (businessKeywords != null)
            {
                foreach (string kw in businessKeywords)
                    if (!string.IsNullOrEmpty(kw)) residual = residual.Replace(kw, "");
            }
            foreach (string m in DeliverableMarkers) residual = residual.Replace(m, "");
            int residualChars = 0;
            foreach (char c in residual) if (char.IsLetterOrDigit(c)) residualChars++;
            if (hits > 0 && residualChars < 40)
            {
                v.Verdict = "FAIL_KEYWORD_STUFFING";
                v.Reason = "关键词堆砌：剔除关键词/交付物标记后实质残文仅 " + residualChars + " 字（score=" + score + "），不判通过";
                return v;
            }
            if (hits == 0)
            {
                v.Verdict = "FAIL_IRRELEVANT";
                v.Reason = "业务关键词 0 命中，答非所问（score=" + score + "）";
                return v;
            }
            if (score >= PassThreshold && hits >= 2 && deliverable && reply.Length >= SubstantiveMinChars)
            {
                v.Verdict = "PASS";
                v.Reason = "实质内容+业务关键词+交付物例子达标（score=" + score + "，关键词命中 " + hits + "）";
                return v;
            }
            v.Verdict = "FAIL_BELOW_THRESHOLD";
            v.Reason = "未达评分门槛 " + PassThreshold + "（score=" + score + "，关键词命中 " + hits + "，交付物例子=" + deliverable + "）";
            return v;
        }

        // 真实通过计数：只数证据完整的 PASS（有 expertId、实际回复、明确未弹网页）。
        public static int CountRealPass(IEnumerable<ExpertTestRecord> records)
        {
            int n = 0;
            if (records == null) return 0;
            foreach (var r in records)
            {
                if (r != null && r.Verdict == "PASS"
                    && !string.IsNullOrEmpty(r.ExpertId)
                    && !string.IsNullOrEmpty(r.ActualReply)
                    && r.WebJumped.HasValue && !r.WebJumped.Value) n++;
            }
            return n;
        }
    }
}
