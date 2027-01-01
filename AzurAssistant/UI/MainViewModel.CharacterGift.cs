using System.Collections.ObjectModel;
using System.Globalization;
using AzurAssistant.Features.CharacterGift;
using AzurAssistant.Runtime;

namespace AzurAssistant.UI;

public sealed record CharacterGiftTargetRow(int Index, string Name, bool CanMoveUp, bool CanMoveDown)
{
    public string DisplayLabel => $"{Index + 1}. {Name}";
}

/// <summary>角色送礼配置与单独启动状态：供一条龙展开设置与主界面独立卡片共用。</summary>
public sealed partial class MainViewModel
{
    private string? _selectedCharacterGiftCandidate;
    private string? _characterGiftLimitText;
    private string? _characterGiftReserveText;
    private string? _characterGiftInputError;
    private Task<Contracts.TaskResult>? _characterGiftCompletion;
    private string? _displayedCharacterGiftTargetsKey;

    public ObservableCollection<CharacterGiftTargetRow> CharacterGiftTargetRows { get; } = [];

    public IReadOnlyList<string> CharacterGiftCandidates => CharacterGiftPreferences.BuiltInCharacters;

    public string SelectedCharacterGiftCandidate
    {
        get => _selectedCharacterGiftCandidate ?? CharacterGiftPreferences.BuiltInCharacters[0];
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _selectedCharacterGiftCandidate == value) return;
            _selectedCharacterGiftCandidate = value;
            Notify(nameof(SelectedCharacterGiftCandidate));
            Notify(nameof(CanAddCharacterGiftTarget));
        }
    }

    public bool CanAddCharacterGiftTarget =>
        CanConfigure
        && CharacterGiftPreferences.IsBuiltInCharacter(SelectedCharacterGiftCandidate)
        && !Settings.CharacterGiftTargets.Contains(SelectedCharacterGiftCandidate, StringComparer.Ordinal);

    public bool HasCharacterGiftTargets => Settings.CharacterGiftTargets.Count > 0;
    public bool HasNoCharacterGiftTargets => Settings.CharacterGiftTargets.Count == 0;

    public bool CharacterGiftPreferenceFavoriteOnly
    {
        get => CharacterGiftPreferences.NormalizePreference(Settings.CharacterGiftPreference) == CharacterGiftPreferences.PreferenceFavoriteOnly;
        set { if (value) SetCharacterGiftPreference(CharacterGiftPreferences.PreferenceFavoriteOnly); }
    }

    public bool CharacterGiftPreferenceFavoriteThenNormal
    {
        get => CharacterGiftPreferences.NormalizePreference(Settings.CharacterGiftPreference) == CharacterGiftPreferences.PreferenceFavoriteThenNormal;
        set { if (value) SetCharacterGiftPreference(CharacterGiftPreferences.PreferenceFavoriteThenNormal); }
    }

    public bool CharacterGiftPreferenceNormalOnly
    {
        get => CharacterGiftPreferences.NormalizePreference(Settings.CharacterGiftPreference) == CharacterGiftPreferences.PreferenceNormalOnly;
        set { if (value) SetCharacterGiftPreference(CharacterGiftPreferences.PreferenceNormalOnly); }
    }

    private void SetCharacterGiftPreference(string preference)
    {
        if (Settings.CharacterGiftPreference == preference) return;
        _characterGiftCompletion = null;
        SaveSettings(Settings with { CharacterGiftPreference = preference });
        Notify(nameof(CharacterGiftPreferenceFavoriteOnly));
        Notify(nameof(CharacterGiftPreferenceFavoriteThenNormal));
        Notify(nameof(CharacterGiftPreferenceNormalOnly));
        Notify(nameof(CharacterGiftMessage));
    }

    public string CharacterGiftLimitText
    {
        get => _characterGiftLimitText ?? Settings.CharacterGiftPerCharacterLimit.ToString(CultureInfo.InvariantCulture);
        set
        {
            var draft = value ?? "";
            _characterGiftLimitText = draft;
            if (CharacterGiftPreferences.TryParsePerCharacterLimit(draft, out var parsed))
            {
                _characterGiftCompletion = null;
                SaveSettings(Settings with { CharacterGiftPerCharacterLimit = parsed });
                ClearOrRefreshCharacterGiftInputError();
            }
            else
            {
                CharacterGiftInputError = $"每角色每日目标数只接受 {CharacterGiftPreferences.MinPerCharacterLimit}–{CharacterGiftPreferences.MaxPerCharacterLimit} 的整数（未保存，仍用上次值 {Settings.CharacterGiftPerCharacterLimit}）。";
            }
            Notify(nameof(CharacterGiftLimitText));
            Notify(nameof(CharacterGiftMessage));
            Notify(nameof(CanRunCharacterGift));
        }
    }

    public string CharacterGiftReserveText
    {
        get => _characterGiftReserveText ?? Settings.CharacterGiftReserveCount.ToString(CultureInfo.InvariantCulture);
        set
        {
            var draft = value ?? "";
            _characterGiftReserveText = draft;
            if (CharacterGiftPreferences.TryParseReserveCount(draft, out var parsed))
            {
                _characterGiftCompletion = null;
                SaveSettings(Settings with { CharacterGiftReserveCount = parsed });
                ClearOrRefreshCharacterGiftInputError();
            }
            else
            {
                CharacterGiftInputError = $"全局库存保留线只接受 {CharacterGiftPreferences.MinReserveCount}–{CharacterGiftPreferences.MaxReserveCount} 的整数（未保存，仍用上次值 {Settings.CharacterGiftReserveCount}）。";
            }
            Notify(nameof(CharacterGiftReserveText));
            Notify(nameof(CharacterGiftMessage));
            Notify(nameof(CanRunCharacterGift));
        }
    }

    public string? CharacterGiftInputError
    {
        get => _characterGiftInputError;
        private set
        {
            if (_characterGiftInputError == value) return;
            _characterGiftInputError = value;
            Notify(nameof(CharacterGiftInputError));
            Notify(nameof(HasCharacterGiftInputError));
            Notify(nameof(CanRunCharacterGift));
        }
    }

    public bool HasCharacterGiftInputError => !string.IsNullOrEmpty(_characterGiftInputError);

    public bool IsCharacterGiftRunning => automation?.IsCharacterGiftRunning == true;

    public bool CanRunCharacterGift =>
        automation is not null && CanConfigure && !HasSettingsError
        && !HasCharacterGiftInputError && Settings.CharacterGiftTargets.Count > 0;

    public string CharacterGiftMessage
    {
        get
        {
            if (IsCharacterGiftRunning) return TaskStatus;
            if (_characterGiftCompletion is { IsCompletedSuccessfully: true }) return _characterGiftCompletion.Result.Message;
            if (_characterGiftCompletion is { IsFaulted: true }) return "上次角色送礼执行异常，请查看日志。";
            if (_characterGiftCompletion is { IsCanceled: true }) return "上次角色送礼已取消。";
            var targets = Settings.CharacterGiftTargets;
            var pref = CharacterGiftPreferences.DescribePreference(
                CharacterGiftPreferences.ParsePreferenceMode(Settings.CharacterGiftPreference));
            if (targets.Count == 0)
                return $"尚未选择目标角色 · 策略：{pref} · 每人目标 {Settings.CharacterGiftPerCharacterLimit} 个 · 保留线 {Settings.CharacterGiftReserveCount}";
            return $"目标：{string.Join(" → ", targets)} · 每人 {Settings.CharacterGiftPerCharacterLimit} 个 · {pref} · 保留线 {Settings.CharacterGiftReserveCount}";
        }
    }

    public void AddCharacterGiftTarget()
    {
        var candidate = SelectedCharacterGiftCandidate;
        if (!CharacterGiftPreferences.IsBuiltInCharacter(candidate)) return;
        var list = Settings.CharacterGiftTargets.ToList();
        if (list.Contains(candidate, StringComparer.Ordinal)) return;
        list.Add(candidate);
        SaveCharacterGiftTargets(list);
    }

    public void RemoveCharacterGiftTarget(string name)
    {
        var list = Settings.CharacterGiftTargets.ToList();
        if (!list.Remove(name)) return;
        SaveCharacterGiftTargets(list);
    }

    public void MoveCharacterGiftTarget(string name, int delta)
    {
        var list = Settings.CharacterGiftTargets.ToList();
        var index = list.IndexOf(name);
        if (index < 0) return;
        var targetIndex = index + delta;
        if (targetIndex < 0 || targetIndex >= list.Count) return;
        (list[index], list[targetIndex]) = (list[targetIndex], list[index]);
        SaveCharacterGiftTargets(list);
    }

    private void SaveCharacterGiftTargets(IReadOnlyList<string> next)
    {
        _characterGiftCompletion = null;
        SaveSettings(Settings with { CharacterGiftTargets = CharacterGiftPreferences.NormalizeTargets(next) });
        SyncCharacterGiftTargetRows();
        Notify(nameof(CanAddCharacterGiftTarget));
        Notify(nameof(HasCharacterGiftTargets));
        Notify(nameof(HasNoCharacterGiftTargets));
        Notify(nameof(CanRunCharacterGift));
        Notify(nameof(CharacterGiftMessage));
    }

    private void ClearOrRefreshCharacterGiftInputError()
    {
        if (!CharacterGiftPreferences.TryParsePerCharacterLimit(CharacterGiftLimitText, out _))
        {
            CharacterGiftInputError = $"每角色每日目标数只接受 {CharacterGiftPreferences.MinPerCharacterLimit}–{CharacterGiftPreferences.MaxPerCharacterLimit} 的整数（未保存，仍用上次值 {Settings.CharacterGiftPerCharacterLimit}）。";
            return;
        }
        if (!CharacterGiftPreferences.TryParseReserveCount(CharacterGiftReserveText, out _))
        {
            CharacterGiftInputError = $"全局库存保留线只接受 {CharacterGiftPreferences.MinReserveCount}–{CharacterGiftPreferences.MaxReserveCount} 的整数（未保存，仍用上次值 {Settings.CharacterGiftReserveCount}）。";
            return;
        }
        CharacterGiftInputError = null;
    }

    private void SyncCharacterGiftTargetRows()
    {
        var targets = Settings.CharacterGiftTargets;
        var key = string.Join("|", targets);
        if (_displayedCharacterGiftTargetsKey == key) return;
        _displayedCharacterGiftTargetsKey = key;
        CharacterGiftTargetRows.Clear();
        for (var i = 0; i < targets.Count; i++)
            CharacterGiftTargetRows.Add(new(i, targets[i], i > 0, i < targets.Count - 1));
    }

    private void RefreshCharacterGift()
    {
        SyncCharacterGiftTargetRows();
        Notify(nameof(CanAddCharacterGiftTarget));
        Notify(nameof(HasCharacterGiftTargets));
        Notify(nameof(HasNoCharacterGiftTargets));
        Notify(nameof(CharacterGiftMessage));
        Notify(nameof(CanRunCharacterGift));
        Notify(nameof(IsCharacterGiftRunning));
    }

    public void RunCharacterGift()
    {
        if (!CanRunCharacterGift || automation is null) return;
        if (automation.StartCharacterGift()) _characterGiftCompletion = automation.Runner.Completion;
        else Report(automation.LastStartError ?? "角色送礼未启动。");
        Refresh();
    }

    public async Task StopCharacterGiftAsync()
    {
        if (automation is not null) await automation.StopCharacterGiftAsync();
        Refresh();
    }
}
