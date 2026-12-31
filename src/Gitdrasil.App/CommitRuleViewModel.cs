using CommunityToolkit.Mvvm.Input;
using Gitdrasil.Core;

namespace Gitdrasil.App;

/// <summary>The open project's rule for commit messages: a hint below the commit box, and a question before breaking it.</summary>
public partial class WorkingTreeViewModel
{
    private CommitRule? Rule => Row.Main.Project is { CommitRule: { } p } && !string.IsNullOrWhiteSpace(p) ? new(p) : null;
    private string? Branch => Row.IsDetached || Row.BranchName == "" ? null : Row.BranchName;

    /// <summary>Merges are left alone: git writes their message.</summary>
    private bool BreaksRule => Rule is { } rule && !IsMerging && !(Amend && Message.StartsWith("Merge ")) && !rule.IsMatch(Message, Branch);

    public bool HasRuleHint => BreaksRule;
    /// <summary>Nothing is typed yet, so nothing is wrong either.</summary>
    public bool IsRuleHintQuiet => Message.Trim() == "";
    public string RuleHint => Rule is not { } rule ? ""
        : (IsRuleHintQuiet ? "Messages in this project start with: " : "This does not follow the project's rule: ") + rule.Describe(Branch);

    private string RuleStart => Rule?.FixedStart(Branch) ?? "";
    public bool CanFillRuleStart => HasRuleHint && RuleStart.Trim() != "" && !Message.StartsWith(RuleStart);
    public string FillRuleLabel => $"Add “{RuleStart.TrimEnd()}”";

    partial void OnMessageChanged(string value) => RuleChanged();

    /// <summary>The message, the branch or the project changed.</summary>
    public void RuleChanged()
    {
        OnPropertyChanged(nameof(HasRuleHint));
        OnPropertyChanged(nameof(IsRuleHintQuiet));
        OnPropertyChanged(nameof(RuleHint));
        OnPropertyChanged(nameof(CanFillRuleStart));
        OnPropertyChanged(nameof(FillRuleLabel));
    }

    [RelayCommand]
    private void FillRuleStart()
    {
        if (CanFillRuleStart) Message = RuleStart + Message.TrimStart();
    }

    /// <summary>Whether to go ahead: the message follows the rule, or the user commits it anyway.</summary>
    private async Task<bool> CheckRuleAsync() => !BreaksRule || await Row.Main.Confirm(
        Amend ? "Amend with this message?" : "Commit with this message?",
        $"It does not follow the rule of project {Row.Main.Project!.Name}.\n\nThe rule: {Rule!.Describe(Branch)}\nYour message: {Message.Trim().Split('\n')[0].Trim()}",
        Amend ? "Amend anyway" : "Commit anyway");
}
