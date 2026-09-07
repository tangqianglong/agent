namespace CodingAgent.Domain.Models;

/// <summary>一次并行生成的候选补丁。候选在通过路径、哈希和工作项边界验证前绝不会写入工作区。</summary>
public sealed class PatchCandidate
{
    public string CandidateId { get; set; } = string.Empty;
    public string Strategy { get; set; } = string.Empty;
    public CodePatch Patch { get; set; } = new();
    public bool IsValid { get; set; }
    public double DeterministicScore { get; set; }
    public List<string> ValidationErrors { get; set; } = [];
}

/// <summary>PatchJudge 对单个候选的多维评分。</summary>
public sealed class PatchCandidateScore
{
    public string CandidateId { get; set; } = string.Empty;
    public int Correctness { get; set; }
    public int Minimality { get; set; }
    public int Maintainability { get; set; }
    public int Security { get; set; }
    public int Testability { get; set; }
    public int Risk { get; set; }
    public int TotalScore { get; set; }
    public string Reasoning { get; set; } = string.Empty;
    public List<string> Concerns { get; set; } = [];
}

/// <summary>候选选择的完整审计记录，可返回 API、持久化到 Job，并供可视化面板展示。</summary>
public sealed class PatchSelectionResult
{
    public string WorkItemId { get; set; } = string.Empty;
    public int Attempt { get; set; }
    public string SelectedCandidateId { get; set; } = string.Empty;
    public string JudgeRole { get; set; } = "PatchJudgeAgent";
    public string Summary { get; set; } = string.Empty;
    public bool UsedFallback { get; set; }
    public List<PatchCandidateScore> Scores { get; set; } = [];
    public List<PatchCandidate> Candidates { get; set; } = [];
}

/// <summary>LLM PatchJudge 的强类型输出。候选补丁本身由调度器按 CandidateId 查找，模型不能返回或替换补丁内容。</summary>
public sealed class PatchJudgeDecision
{
    public string SelectedCandidateId { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public List<PatchCandidateScore> Scores { get; set; } = [];
}
