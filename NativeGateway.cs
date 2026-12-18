using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace PortalAgent
{
    /// <summary>
    /// Unified native gateway contract for the company model/expert surface.
    /// This is the only path the desktop Agent should use for company models,
    /// experts, streaming and tool calls. It must not be implemented by
    /// driving an offscreen Desktop Agent web page, reading cookies or copying tokens.
    /// </summary>
    public interface ICompanyGateway
    {
        Task<GatewayResult<GatewayStatus>> GetStatusAsync(string userId);
        Task<GatewayResult<List<ModelInfo>>> ListModelsAsync(string userId);
        Task<GatewayResult<List<ExpertSummary>>> ListExpertsAsync(string userId);
        Task<GatewayResult<ExpertDetail>> GetExpertAsync(string userId, string expertId);
        Task<GatewayResult<ChatResult>> ChatAsync(string userId, ChatRequest request, Action<ChatDelta> onDelta);
        Task<GatewayResult<ToolCallResult>> InvokeToolAsync(string userId, ToolCallRequest request);
        Task<GatewayResult<ExpertTestRecord>> TestExpertAsync(string userId, ExpertTestRequest request);
        Task<GatewayResult<LoginState>> StartLoginAsync(string provider);
        Task<GatewayResult<LoginState>> PollLoginAsync(string loginId);
        Task<GatewayResult<bool>> LogoutAsync(string userId);
    }

    public sealed class GatewayResult<T>
    {
        public bool Ok { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string State { get; set; }
        public T Data { get; set; }
    }

    public sealed class GatewayAuth
    {
        public string UserId { get; set; }
        public bool Authenticated { get; set; }
        public string Mode { get; set; }
        public string Detail { get; set; }
    }

    public sealed class GatewayProviderStatus
    {
        public string Name { get; set; }
        public string State { get; set; }
        public string Detail { get; set; }
    }

    public sealed class GatewayStatus
    {
        public GatewayAuth Auth { get; set; }
        public List<GatewayProviderStatus> Providers { get; set; }
        public string ContractVersion { get; set; }
    }

    public sealed class ModelInfo
    {
        public string ModelId { get; set; }
        public string DisplayName { get; set; }
        public string Provider { get; set; }
        public string State { get; set; }
        public string Detail { get; set; }
    }

    public sealed class ExpertSummary
    {
        public string ExpertId { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string Owner { get; set; }
        public string Team { get; set; }
        public string Source { get; set; }
        public string IdentityStatus { get; set; }
        public string Description { get; set; }
        public string ManifestHash { get; set; }
    }

    public sealed class ExpertDetail
    {
        public string ExpertId { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string Owner { get; set; }
        public string Team { get; set; }
        public string Source { get; set; }
        public string IdentityStatus { get; set; }
        public string SystemPrompt { get; set; }
        public string Greeting { get; set; }
        public List<string> SkillIds { get; set; }
        public List<string> ToolIds { get; set; }
        public List<string> SourceSpaceIds { get; set; }
        public string ManifestHash { get; set; }
    }

    public sealed class ChatRequest
    {
        public string ExpertId { get; set; }
        public string ModelId { get; set; }
        public string Prompt { get; set; }
        public string SessionId { get; set; }
        public bool Stream { get; set; }
        public bool ToolsEnabled { get; set; }
    }

    public sealed class ChatDelta
    {
        public string Text { get; set; }
        public bool Done { get; set; }
        public string ToolCallId { get; set; }
        public string ToolId { get; set; }
    }

    public sealed class ChatResult
    {
        public string Text { get; set; }
        public string FinishReason { get; set; }
        public List<ToolCallResult> ToolCalls { get; set; }
        public string TraceId { get; set; }
    }

    public sealed class ToolCallRequest
    {
        public string SessionId { get; set; }
        public string ToolCallId { get; set; }
        public string ToolId { get; set; }
        public string ArgumentsJson { get; set; }
    }

    public sealed class ToolCallResult
    {
        public string ToolCallId { get; set; }
        public string ToolId { get; set; }
        public bool Ok { get; set; }
        public string ResultJson { get; set; }
        public List<string> SourceIds { get; set; }
        public string ErrorCode { get; set; }
    }

    public sealed class ExpertTestRequest
    {
        public string ExpertId { get; set; }
        public string ExpertName { get; set; }
        public string ExpectedVersion { get; set; }
        public string SummonPrefill { get; set; }
        public string Question { get; set; }
        public string SessionId { get; set; }
    }

    public sealed class ExpertTestRecord
    {
        public string RecordVersion { get; set; }
        public string RecordId { get; set; }
        public string ExpertId { get; set; }
        public string ExpertName { get; set; }
        public string IdentityStatus { get; set; }
        public string Source { get; set; }
        public string SummonPrefill { get; set; }
        public string ActualReply { get; set; }
        public bool? WebJumped { get; set; }
        public string Verdict { get; set; }
        public string Reason { get; set; }
        public string FailureCode { get; set; }
        public string EvidenceLevel { get; set; }
        public string ToolCallId { get; set; }
        public List<string> SourceIds { get; set; }
        public string StartedAt { get; set; }
        public string FinishedAt { get; set; }
        public int Score { get; set; }            // ExpertVerdictJudge score 0-100
        public int KeywordHits { get; set; }
        public bool HasDeliverable { get; set; }
    }

    public sealed class LoginState
    {
        public string LoginId { get; set; }
        public string Provider { get; set; }
        public string State { get; set; }
        public string QrUrl { get; set; }
        public string DeviceCode { get; set; }
        public string UserId { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>
    /// Safe fallback while the company provides no official Desktop Agent/LLM gateway
    /// credentials. Every method fails closed; no offscreen web page is used.
    /// When an official adapter is available, set CompanyGatewayProvider.Current.
    /// </summary>
    public sealed class UnavailableCompanyGateway : ICompanyGateway
    {
        private static GatewayResult<T> Pending<T>(string code, string message)
        {
            var r = new GatewayResult<T>();
            r.Ok = false;
            r.Code = code;
            r.Message = message;
            r.State = "pending_official";
            return r;
        }

        private static GatewayStatus StatusSnapshot(string requestedUserId)
        {
            var ws = UserWorkspace.Current;
            var s = new GatewayStatus();
            s.ContractVersion = "native-gateway-1.0";
            s.Auth = new GatewayAuth
            {
                Authenticated = ws.Authenticated,
                UserId = ws.UserId ?? requestedUserId,
                Mode = ws.Mode,
                Detail = "登录状态：" + (ws.LoginStateLabel ?? ws.LoginState) + "（" + ws.LoginState + "）；本地身份指针不含密钥"
            };
            s.Providers = new List<GatewayProviderStatus>();
            s.Providers.Add(new GatewayProviderStatus { Name = "portal", State = "pending_official", Detail = "Desktop Agent 专家/技能/空间/数据官方接口未提供；离屏网页驱动已从外部模型/专家链路移除" });
            s.Providers.Add(new GatewayProviderStatus { Name = "llm", State = "pending_official", Detail = "外部 LLM 官方接口未提供；DeepSeek 自有 Key 不是外部模型" });
            s.Providers.Add(new GatewayProviderStatus { Name = "external_data_cli", State = "blocked_EXTERNAL_BLOCKED", Detail = "登录状态示例；数据接口仍 EXTERNAL_BLOCKED，不经由本网关重试/绕过" });
            s.Providers.Add(new GatewayProviderStatus { Name = "login", State = "blocked_native_qr", Detail = "原生企业通讯/微信/SSO 设备码接口未提供；Desktop Agent 网页扫码入口已停用，不冒充原生登录" });
            return s;
        }

        public Task<GatewayResult<GatewayStatus>> GetStatusAsync(string userId)
        {
            var r = new GatewayResult<GatewayStatus>();
            r.Ok = true;
            r.Code = "OK";
            r.State = "pending_official";
            r.Message = "原生外部接口尚未接通";
            r.Data = StatusSnapshot(userId);
            return Task.FromResult(r);
        }

        public Task<GatewayResult<List<ModelInfo>>> ListModelsAsync(string userId)
        {
            return Task.FromResult(Pending<List<ModelInfo>>("BLOCKED_PENDING_OFFICIAL", "外部模型列表接口未接通；未调用离屏网页"));
        }

        public Task<GatewayResult<List<ExpertSummary>>> ListExpertsAsync(string userId)
        {
            return Task.FromResult(Pending<List<ExpertSummary>>("BLOCKED_PENDING_OFFICIAL", "Desktop Agent 官方专家列表接口未接通；未调用离屏网页"));
        }

        public Task<GatewayResult<ExpertDetail>> GetExpertAsync(string userId, string expertId)
        {
            return Task.FromResult(Pending<ExpertDetail>("BLOCKED_PENDING_OFFICIAL", "Desktop Agent 官方专家详情接口未接通；无 expertId 可用"));
        }

        public Task<GatewayResult<ChatResult>> ChatAsync(string userId, ChatRequest request, Action<ChatDelta> onDelta)
        {
            string code = string.IsNullOrEmpty(request != null ? request.ExpertId : null) ? "BLOCKED_PENDING_OFFICIAL" : "BLOCKED_PENDING_OFFICIAL";
            return Task.FromResult(Pending<ChatResult>(code, "外部模型/专家对话接口未接通；未调用离屏网页"));
        }

        public Task<GatewayResult<ToolCallResult>> InvokeToolAsync(string userId, ToolCallRequest request)
        {
            return Task.FromResult(Pending<ToolCallResult>("BLOCKED_PENDING_OFFICIAL", "公司工具调用接口未接通；未调用离屏网页"));
        }

        public Task<GatewayResult<ExpertTestRecord>> TestExpertAsync(string userId, ExpertTestRequest request)
        {
            string now = DateTime.UtcNow.ToString("o");
            bool hasId = request != null && !string.IsNullOrEmpty(request.ExpertId);
            var judged = ExpertVerdictJudge.Judge(hasId ? request.ExpertId : null,
                request != null ? request.SummonPrefill : null, null, null, null, null);
            var rec = new ExpertTestRecord
            {
                RecordVersion = "1.0",
                RecordId = "run-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"),
                ExpertId = hasId ? request.ExpertId : null,
                ExpertName = request != null ? request.ExpertName : null,
                IdentityStatus = hasId ? "confirmed" : "pending",
                Source = "native_gateway",
                SummonPrefill = request != null ? request.SummonPrefill : null,
                ActualReply = null,
                WebJumped = null,
                Verdict = judged.Verdict,
                Reason = judged.Reason,
                FailureCode = judged.Verdict,
                Score = judged.Score,
                KeywordHits = judged.KeywordHits,
                HasDeliverable = judged.HasDeliverable,
                EvidenceLevel = "NOT_RUN",
                ToolCallId = null,
                SourceIds = new List<string>(),
                StartedAt = now,
                FinishedAt = now
            };
            var r = new GatewayResult<ExpertTestRecord>();
            r.Ok = false;
            r.Code = rec.FailureCode;
            r.Message = rec.Reason;
            r.State = "blocked";
            r.Data = rec;
            return Task.FromResult(r);
        }

        public Task<GatewayResult<LoginState>> StartLoginAsync(string provider)
        {
            var r = Pending<LoginState>("BLOCKED_NATIVE_QR", "原生企业通讯/微信/SSO 设备码接口未提供；不生成二维码、不冒充扫码登录");
            r.Data = new LoginState { Provider = provider, State = LoginStateMachine.BlockedPendingOfficial, Detail = "待公司提供官方扫码/设备码接口；不进入扫码中、不冒充已登录" };
            return Task.FromResult(r);
        }

        public Task<GatewayResult<LoginState>> PollLoginAsync(string loginId)
        {
            var r = Pending<LoginState>("BLOCKED_NATIVE_QR", "没有原生登录会话可轮询");
            r.Data = new LoginState { LoginId = loginId, State = LoginStateMachine.BlockedPendingOfficial, Detail = "待公司提供官方扫码/设备码接口" };
            return Task.FromResult(r);
        }

        public Task<GatewayResult<bool>> LogoutAsync(string userId)
        {
            var r = new GatewayResult<bool>();
            r.Ok = true;
            r.Code = "LOGOUT_LOCAL_ONLY";
            r.State = "local_only";
            r.Message = "已清除本地会话身份标记；官方登录适配器需同时吊销服务端票据";
            r.Data = true;
            return Task.FromResult(r);
        }
    }

    public static class CompanyGatewayProvider
    {
        private static ICompanyGateway _current = new UnavailableCompanyGateway();

        public static ICompanyGateway Current
        {
            get { return _current; }
            set { if (value != null) _current = value; }
        }
    }
}
