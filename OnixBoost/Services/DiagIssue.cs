using System;
using System.Threading.Tasks;

namespace OnixBoost.Services;

public sealed class DiagIssue
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Hint { get; init; } = "";
    public string FixLabel { get; init; } = "Исправить";
    public Func<Task>? Fix { get; init; }
    public bool HasFix => Fix != null;
}
