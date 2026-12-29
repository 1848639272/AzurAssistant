namespace AzurAssistant.Features.KiboDuel;

/// <summary>
/// 信息汇总层：对原始识别结果做页面去抖、遮挡冻结、能量滤波、8 卡台账维护与动作回执闭环。
/// 完全无 WPF/OpenCV 依赖，可在无头仿真中直接测试。
/// </summary>
public sealed class DuelStateTracker(KiboDuelTiming timing)
{
    private readonly KiboDuelTiming _timing = timing;

    private DuelPage _stablePage = DuelPage.Unknown;
    private DuelPage _pendingPage = DuelPage.Unknown;
    private int _pendingPageStreak;

    private readonly List<DuelCardDescriptor> _roster = [];
    private readonly List<DuelCardDescriptor> _enemyRoster = [];
    private readonly HashSet<int> _deadEnemyRosterIndices = [];
    private readonly HashSet<int> _lockedEditorSlots = [];
    private readonly HashSet<string> _failedEditorCardKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _addedEditorCardKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removedEditorNames = new(StringComparer.Ordinal);
    private int _editorScrollCount;
    private int _editorBoxTurnCount;
    private int _consecutiveSaveFailures;
    private bool _pendingSaveCheck;
    private int? _assumedFocusedEmptySlot;

    private double _playerHp = 1.0;
    private double _enemyHp = 1.0;
    private int? _timerSeconds;
    private int _energy;
    private int _pendingEnergy = -1;
    private int _pendingEnergyStreak;
    private int _playerWaiting;
    private int _playerDead;
    private int _enemyActive;
    private int _enemyWaiting;
    private int _enemyDead;
    private List<TrackedActiveUnit> _activeAllies = [];
    private List<TrackedActiveUnit> _activeEnemies = [];
    private readonly List<DuelCardDescriptor> _deployedAllies = [];
    private DuelCardDescriptor? _selectedStarterCard;
    private DuelCardDescriptor? _pendingSummonCard;
    private List<TrackedHandCard> _handCards = [];
    private List<TrackedReplaceSlot> _replaceSlots = [];
    private int _replaceEmptyStreak;
    private bool _energyTooltipOccluded;
    private bool _handRecheckPending;
    private int _allyDropStreak;
    private int _enemyDropStreak;

    private TimeSpan _cooldownUntil = TimeSpan.MinValue;
    private TimeSpan _summonOccludedUntil = TimeSpan.MinValue;
    private TimeSpan _deployPendingUntil = TimeSpan.MinValue;
    private TimeSpan _pendingSummonUntil = TimeSpan.MinValue;
    private int _expectedActiveCount;
    private int _preDeployEnergy;
    private DuelCardDescriptor? _pendingDeployCard;
    private DuelDeployZone? _pendingDeployZone;
    private DuelCardDescriptor? _lastDeployCard;
    private TimeSpan _lastDeployAt = TimeSpan.MinValue;
    private bool _lastDeploySpeculativeEnergySpent;

    private int _matchesPlayed;
    private int _victories;
    private int _defeats;
    private bool _currentResultCounted;
    private int _consecutiveUnknownFrames;
    private string? _opponentName;

    private RawLobbyInfo? _lastLobby;
    private RawEditorInfo? _lastEditor;
    private RawStarterInfo? _lastStarter;
    private RawResultInfo? _lastResult;

    public DuelPage StablePage => _stablePage;
    public int MatchesPlayed => _matchesPlayed;
    public int Victories => _victories;
    public int Defeats => _defeats;
    public IReadOnlyList<DuelCardDescriptor> DeckRoster => _roster;
    public IReadOnlyList<DuelCardDescriptor> EnemyRoster => _enemyRoster;

    public DuelState Update(RawDuelObservation obs)
    {
        var now = obs.Timestamp;
        if (obs.Page == DuelPage.Unknown) _consecutiveUnknownFrames++;
        else _consecutiveUnknownFrames = 0;

        var previousPage = _stablePage;
        UpdateStablePage(obs.Page);

        // Entering a fresh match resets per-match battle transients while keeping the roster.
        if (_stablePage == DuelPage.StarterSelect && previousPage != DuelPage.StarterSelect)
        {
            _selectedStarterCard = null;
            ResetBattleTransients();
            _currentResultCounted = false;
        }
        else if (_stablePage == DuelPage.Battle && previousPage is DuelPage.Loading or DuelPage.StarterSelect or DuelPage.Result or DuelPage.Unknown)
        {
            if (previousPage != DuelPage.Unknown || _timerSeconds is null)
            {
                ResetBattleTransients();
                _currentResultCounted = false;
            }
        }

        // Moving to a new page confirms the previous page's click took effect, while entry-animated pages settle first.
        if (_stablePage != previousPage)
        {
            if (_stablePage == DuelPage.StarterSelect)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(900);
            else if (_stablePage == DuelPage.LineupEditor)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(850);
            else if (_stablePage == DuelPage.Lobby && previousPage == DuelPage.LineupEditor)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
            else if (_stablePage == DuelPage.BattleReplace)
            {
                _cooldownUntil = now + _timing.EffectiveReplaceEntrySettle;
                _pendingSummonUntil = TimeSpan.MinValue;
                _pendingSummonCard = null;
                if (_pendingDeployCard is null && _lastDeployCard is not null && (now - _lastDeployAt) <= TimeSpan.FromSeconds(5))
                {
                    _pendingDeployCard = _lastDeployCard;
                    _deployPendingUntil = now + _timing.ReplaceConfirmTimeout;
                    if (_lastDeploySpeculativeEnergySpent)
                    {
                        _energy = Math.Min(KiboDuelLayout.MaxEnergy, _energy + 1);
                        _lastDeploySpeculativeEnergySpent = false;
                    }
                }
            }
            else if (_stablePage == DuelPage.Battle && previousPage is DuelPage.Loading or DuelPage.StarterSelect or DuelPage.Unknown or DuelPage.Result)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(1200);
            else if (_stablePage == DuelPage.Battle && previousPage == DuelPage.BattleReplace)
            {
                var capped = now + _timing.ActionCooldown;
                if (_cooldownUntil > capped) _cooldownUntil = capped;
            }
            else if (_stablePage == DuelPage.BattleAbandon)
                _cooldownUntil = TimeSpan.MinValue;
            else if (_stablePage == DuelPage.ResultLevelUp)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
            else if (_stablePage == DuelPage.Result)
                _cooldownUntil = now + TimeSpan.FromMilliseconds(500);
            else if (previousPage != DuelPage.Unknown && _stablePage is DuelPage.Lobby or DuelPage.Battle)
                _cooldownUntil = TimeSpan.MinValue;
        }

        // Entering editor resets scroll counters when coming from lobby.
        if (_stablePage == DuelPage.LineupEditor && previousPage == DuelPage.Lobby)
        {
            _editorScrollCount = 0;
            _editorBoxTurnCount = 0;
            _failedEditorCardKeys.Clear();
            _addedEditorCardKeys.Clear();
            _removedEditorNames.Clear();
            _lastRemovedEditorSlot = null;
            _lastRemovedEditorName = null;
            _lastRemovedOccupiedCount = null;
            _consecutiveSaveFailures = 0;
            _pendingSaveCheck = false;
            _assumedFocusedEmptySlot = null;
        }
        else if (_stablePage != DuelPage.LineupEditor && previousPage == DuelPage.LineupEditor)
        {
            _consecutiveSaveFailures = 0;
            _pendingSaveCheck = false;
            _assumedFocusedEmptySlot = null;
        }

        // Update cached page payloads and merge roster information.
        if (obs.Lobby is { } lobby)
        {
            _lastLobby = lobby;
            if (!string.IsNullOrWhiteSpace(lobby.OpponentName)) _opponentName = lobby.OpponentName;
            if (lobby.EnemyCards is { Count: > 0 } enemies)
            {
                _enemyRoster.Clear();
                _enemyRoster.AddRange(enemies);
            }
        }
        if (obs.Editor is { } editor)
        {
            _lastEditor = editor;
            var occupiedCount = editor.RightSlots.Count(s => s.Occupied);
            if (_pendingSaveCheck && now >= _cooldownUntil)
            {
                _consecutiveSaveFailures++;
                _pendingSaveCheck = false;
            }
            if (editor.CannotModifyToastVisible)
            {
                _assumedFocusedEmptySlot = null;
                if (_lastRemovedEditorSlot is { } lockedSlot)
                {
                    _lockedEditorSlots.Add(lockedSlot);
                    _lastRemovedEditorSlot = null;
                    _lastRemovedEditorName = null;
                    _lastRemovedOccupiedCount = null;
                }
                // 加卡弹「无法修改」说明焦点槽位是固定试用位，不要拉黑左侧卡，延长冷却交由策略先切空位。
                if (_lastAddCardKey is not null)
                {
                    _lastAddCardKey = null;
                    _lastAddOccupiedCount = null;
                    _consecutiveFailedAdds = 0;
                    _cooldownUntil = now + TimeSpan.FromMilliseconds(1000);
                }
            }
            else if (_lastRemovedEditorSlot is not null && now >= _cooldownUntil)
            {
                if (_lastRemovedOccupiedCount is { } beforeRm && occupiedCount < beforeRm)
                {
                    if (_lastRemovedEditorName is { Length: > 0 } normRm)
                        _removedEditorNames.Add(normRm);
                    _consecutiveSaveFailures = 0;
                }
                _lastRemovedEditorSlot = null;
                _lastRemovedEditorName = null;
                _lastRemovedOccupiedCount = null;
            }
            else if (_lastAddCardKey is not null && now >= _cooldownUntil)
            {
                if (_lastAddOccupiedCount is { } before && occupiedCount > before)
                {
                    _addedEditorCardKeys.Add(_lastAddCardKey);
                    _lastAddCardKey = null;
                    _lastAddOccupiedCount = null;
                    _consecutiveFailedAdds = 0;
                    _trackedAddKeyForFailure = null;
                }
                else if (editor.RightSlots.Any(s => !s.Occupied && s.IsFocused))
                {
                    // 空槽位已选中但连续 2 次点击同一卡仍未上阵，跳过该卡避免死循环。
                    if (++_consecutiveFailedAdds >= 2)
                    {
                        _failedEditorCardKeys.Add(_lastAddCardKey);
                        _lastAddCardKey = null;
                        _lastAddOccupiedCount = null;
                        _consecutiveFailedAdds = 0;
                    }
                    else
                    {
                        _lastAddCardKey = null;
                        _lastAddOccupiedCount = null;
                    }
                }
            }
            if (_assumedFocusedEmptySlot is { } assumedIdx
                && (assumedIdx < 0 || assumedIdx >= editor.RightSlots.Count || editor.RightSlots[assumedIdx].Occupied))
            {
                _assumedFocusedEmptySlot = null;
            }
            if (now >= _cooldownUntil)
                MergeRosterFromEditor(editor);
        }
        if (obs.Starter is { } starter)
        {
            _lastStarter = starter;
            MergeRosterFromStarter(starter);
        }
        if (obs.Battle is { } battle)
        {
            UpdateBattleState(battle, now);
        }

        if (_stablePage == DuelPage.BattleReplace && obs.Page == DuelPage.BattleReplace
            && now >= _cooldownUntil && _energy > 0 && _replaceSlots.Count == 0)
        {
            _replaceEmptyStreak++;
        }
        else
        {
            _replaceEmptyStreak = 0;
        }
        if (obs.Result is { } result)
        {
            _lastResult = result;
            if (_stablePage == DuelPage.Result && !_currentResultCounted && result.IsVictory is { } won)
            {
                _currentResultCounted = true;
                _matchesPlayed++;
                if (won) _victories++;
                else _defeats++;
            }
        }

        // Expire pending deploy intent once we leave placing/replace or timeout passes.
        if (_deployPendingUntil != TimeSpan.MinValue && now >= _deployPendingUntil
            && _stablePage is not (DuelPage.BattlePlacing or DuelPage.BattleReplace))
        {
            _deployPendingUntil = TimeSpan.MinValue;
            _pendingDeployCard = null;
            _pendingDeployZone = null;
        }

        return new DuelState(
            Page: _stablePage,
            RawPage: obs.Page,
            Timestamp: now,
            FrameId: obs.FrameId,
            DeckRoster: _roster.ToArray(),
            PlayerHpRatio: _playerHp,
            EnemyHpRatio: _enemyHp,
            TimerSeconds: _timerSeconds,
            Energy: _energy,
            LeftHudOccluded: (obs.Battle?.LeftHudOccluded ?? false) || now < _summonOccludedUntil,
            RightHudOccluded: obs.Battle?.RightHudOccluded ?? false,
            InActionCooldown: now < _cooldownUntil,
            PendingDeployInProgress: now < _deployPendingUntil
                || _stablePage is DuelPage.BattlePlacing or DuelPage.BattleReplace
                || (now < _pendingSummonUntil && _expectedActiveCount >= KiboDuelLayout.MaxActiveOnField && _activeAllies.Count < _expectedActiveCount),
            PendingDeployCard: _pendingDeployCard,
            PendingDeployZone: _pendingDeployZone,
            ActiveAllies: _activeAllies.ToArray(),
            HandCards: _handCards.ToArray(),
            PlayerWaitingCount: _playerWaiting,
            PlayerDeadCount: _playerDead,
            EnemyActiveCount: _enemyActive,
            ReplaceSlots: _replaceSlots.ToArray(),
            Lobby: obs.Lobby ?? (_stablePage == DuelPage.Lobby ? _lastLobby : null),
            Editor: obs.Editor ?? (_stablePage == DuelPage.LineupEditor ? _lastEditor : null),
            Starter: obs.Starter ?? (_stablePage == DuelPage.StarterSelect ? _lastStarter : null),
            Result: obs.Result ?? (_stablePage == DuelPage.Result ? _lastResult : null),
            LockedEditorSlots: new HashSet<int>(_lockedEditorSlots),
            FailedEditorCardKeys: new HashSet<string>(_failedEditorCardKeys, StringComparer.Ordinal),
            EditorScrollCount: _editorScrollCount,
            EditorBoxTurnCount: _editorBoxTurnCount,
            MatchesPlayed: _matchesPlayed,
            Victories: _victories,
            Defeats: _defeats,
            ConsecutiveUnknownFrames: _consecutiveUnknownFrames,
            HasWorldInteractPrompt: obs.HasWorldInteractPrompt,
            OpponentName: _opponentName,
            AddedEditorCardKeys: new HashSet<string>(_addedEditorCardKeys, StringComparer.Ordinal),
            ReplaceEmptyStreak: _replaceEmptyStreak,
            EnergyTooltipOccluded: _energyTooltipOccluded,
            RemovedEditorNames: new HashSet<string>(_removedEditorNames, StringComparer.Ordinal),
            ConsecutiveSaveFailures: _consecutiveSaveFailures,
            AssumedFocusedEmptySlot: _assumedFocusedEmptySlot,
            EnemyRoster: _enemyRoster.ToArray(),
            ActiveEnemies: _activeEnemies.ToArray(),
            EnemyWaitingCount: _enemyWaiting,
            EnemyDeadCount: _enemyDead,
            HandTooltipVisible: obs.Battle?.HandTooltipVisible == true,
            HandRecheckPending: _handRecheckPending);
    }

    private int? _lastRemovedEditorSlot;
    private string? _lastRemovedEditorName;
    private int? _lastRemovedOccupiedCount;
    private string? _lastAddCardKey;
    private int? _lastAddOccupiedCount;
    private int _consecutiveFailedAdds;
    private string? _trackedAddKeyForFailure;

    public void RecordAction(ActionReceipt receipt)
    {
        var now = receipt.Timestamp;
        if (receipt.CannotModifySlot && receipt.EditorSlotIndex is { } locked)
            _lockedEditorSlots.Add(locked);

        if (receipt.ActionTag == "remove-slot" && receipt.EditorSlotIndex is { } removed)
        {
            _lastRemovedEditorSlot = removed;
            var normRm = DuelCardDescriptor.NormalizeName(receipt.RemovedEditorCardName);
            _lastRemovedEditorName = normRm.Length > 0 ? normRm : null;
            _lastRemovedOccupiedCount = receipt.OccupiedBeforeAction;
            _addedEditorCardKeys.Clear();
            _assumedFocusedEmptySlot = null;
            _consecutiveSaveFailures = 0;
            _pendingSaveCheck = false;
        }

        if (receipt.ActionTag == "add-card" && receipt.AddedEditorCardKey is { Length: > 0 } addedKey)
        {
            if (_trackedAddKeyForFailure != addedKey)
            {
                _trackedAddKeyForFailure = addedKey;
                _consecutiveFailedAdds = 0;
            }
            _lastAddCardKey = addedKey;
            _lastAddOccupiedCount = receipt.OccupiedBeforeAction;
            _assumedFocusedEmptySlot = null;
            _consecutiveSaveFailures = 0;
            _pendingSaveCheck = false;
        }

        if (receipt.FailedEditorCardKey is { Length: > 0 } failedKey)
            _failedEditorCardKeys.Add(failedKey);

        if (receipt.ScrolledEditor)
        {
            _editorScrollCount++;
            _addedEditorCardKeys.Clear();
        }
        if (receipt.TurnedEditorBox)
        {
            _editorBoxTurnCount++;
            _editorScrollCount = 0;
            _addedEditorCardKeys.Clear();
        }

        if (!receipt.Succeeded) return;

        if (receipt.ActionTag == "deploy-start")
        {
            _pendingDeployCard = receipt.DeployedCard;
            _pendingDeployZone = receipt.DeployedZone;
            _deployPendingUntil = now + _timing.DeployConfirmTimeout;
            _cooldownUntil = now + TimeSpan.FromMilliseconds(250);
        }
        else if (receipt.ActionTag is "confirm-replace" or "confirm-replace-click")
        {
            _pendingSummonCard = null;
            if (receipt.DeployedCard is { } incomingCard
                && _deployedAllies.Count == _activeAllies.Count
                && _deployedAllies.Count > 0)
            {
                DuelCardDescriptor? replacedCard = null;
                var slotIdx = receipt.ReplaceSlotNumber is >= 1 and <= KiboDuelLayout.MaxActiveOnField
                    ? receipt.ReplaceSlotNumber.Value - 1
                    : -1;
                if (slotIdx >= 0 && slotIdx < _activeAllies.Count)
                    replacedCard = _activeAllies[slotIdx].Card;

                var removeIdx = -1;
                if (replacedCard is not null)
                    removeIdx = _deployedAllies.FindIndex(c => SameCard(c, replacedCard));
                if (removeIdx < 0 && slotIdx >= 0 && slotIdx < _deployedAllies.Count)
                    removeIdx = slotIdx;
                if (removeIdx >= 0)
                    _deployedAllies.RemoveAt(removeIdx);

                if (_deployedAllies.All(c => !SameCard(c, incomingCard))
                    && _deployedAllies.Count < KiboDuelLayout.MaxActiveOnField)
                {
                    _deployedAllies.Add(incomingCard);
                }
            }
            _energy = Math.Max(0, _energy - 1);
            _pendingEnergy = -1;
            _pendingEnergyStreak = 0;
            _cooldownUntil = now + _timing.EffectiveReplacePostConfirmCooldown;
            _summonOccludedUntil = now + _timing.EffectiveReplacePostConfirmCooldown;
            _deployPendingUntil = TimeSpan.MinValue;
            _pendingDeployCard = null;
            _pendingDeployZone = null;
            _lastDeployCard = null;
            _lastDeploySpeculativeEnergySpent = false;
            _replaceEmptyStreak = 0;
        }
        else if (receipt.ActionTag == "dismiss-abandon")
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
        }
        else if (receipt.ActionTag == "park-hand")
        {
            _handRecheckPending = true;
            _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
        }
        else if (receipt.ActionTag == "dismiss-tooltip")
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
        }
        else if (receipt.ConsumedEnergy)
        {
            if (receipt.ActionTag is "deploy-card" or "click-deploy")
            {
                _lastDeployCard = receipt.DeployedCard;
                _lastDeployAt = now;
                _lastDeploySpeculativeEnergySpent = !receipt.TriggeredReplace;
                if (!receipt.TriggeredReplace)
                {
                    _preDeployEnergy = _energy;
                    _expectedActiveCount = Math.Min(KiboDuelLayout.MaxActiveOnField, _activeAllies.Count + 1);
                    _pendingSummonUntil = now + TimeSpan.FromMilliseconds(4800);
                    _pendingSummonCard = receipt.DeployedCard;
                }
            }
            _energy = Math.Max(0, _energy - 1);
            _pendingEnergy = -1;
            _pendingEnergyStreak = 0;
            _cooldownUntil = now + _timing.ActionCooldown;
            _summonOccludedUntil = now + _timing.SummonOcclusionWindow;
            _deployPendingUntil = TimeSpan.MinValue;
            _pendingDeployCard = null;
            _pendingDeployZone = null;
        }
        else if (receipt.TriggeredReplace)
        {
            if (receipt.ActionTag is "deploy-card" or "click-deploy")
            {
                _lastDeployCard = receipt.DeployedCard;
                _lastDeployAt = now;
                _lastDeploySpeculativeEnergySpent = false;
            }
            _pendingDeployCard = receipt.DeployedCard;
            // 场地已经点击，保留待替换卡牌，但残留的投放提示不能再次触发点击。
            _pendingDeployZone = null;
            _deployPendingUntil = now + _timing.ReplaceConfirmTimeout;
        }
        else if (receipt.ActionTag is "cancel-replace")
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(450);
            _deployPendingUntil = TimeSpan.MinValue;
            _pendingDeployCard = null;
            _pendingDeployZone = null;
            _lastDeployCard = null;
            _lastDeploySpeculativeEnergySpent = false;
        }
        else if (receipt.ActionTag == "dismiss-levelup")
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(850);
        }
        else if (receipt.ClickedRematch)
        {
            // 点击后仍可能收到上一局结算画面。只有识别到下一局首发或战斗才重置计数。
            _selectedStarterCard = null;
            ResetBattleTransients();
            _cooldownUntil = now + TimeSpan.FromMilliseconds(1200);
        }
        else if (receipt.ClickedExit)
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(1000);
        }
        else if (receipt.ActionTag is "open-editor" or "save-lineup")
        {
            if (receipt.ActionTag == "save-lineup") _pendingSaveCheck = true;
            _cooldownUntil = now + TimeSpan.FromMilliseconds(1200);
        }
        else if (receipt.ActionTag == "select-right-slot")
        {
            _assumedFocusedEmptySlot = receipt.EditorSlotIndex;
            _cooldownUntil = now + TimeSpan.FromMilliseconds(650);
        }
        else if (receipt.ActionTag is "add-card" or "remove-slot" or "scroll-left" or "next-box")
        {
            _cooldownUntil = now + _timing.EffectiveEditorActionCooldown;
        }
        else if (receipt.ActionTag == "start-duel")
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(1500);
        }
        else if (receipt.ActionTag == "select-starter")
        {
            if (receipt.DeployedCard is { } starterCard)
            {
                _selectedStarterCard = starterCard;
                _deployedAllies.Clear();
                _deployedAllies.Add(starterCard);
            }
            _cooldownUntil = now + TimeSpan.FromMilliseconds(600);
        }
        else if (receipt.ActionTag.StartsWith("dryrun-", StringComparison.Ordinal))
        {
            _cooldownUntil = now + TimeSpan.FromMilliseconds(1000);
        }
    }

    private void UpdateStablePage(DuelPage rawPage)
    {
        if (rawPage == _stablePage)
        {
            _pendingPage = rawPage;
            _pendingPageStreak = 0;
            return;
        }

        // High-priority interactive overlays and high-confidence full screens respond immediately.
        var immediate = rawPage is DuelPage.BattlePlacing or DuelPage.BattleReplace or DuelPage.BattleAbandon or DuelPage.Result or DuelPage.ResultLevelUp
            or DuelPage.StarterSelect or DuelPage.Lobby or DuelPage.LineupEditor;
        if (immediate || _stablePage == DuelPage.Unknown)
        {
            _stablePage = rawPage;
            _pendingPage = rawPage;
            _pendingPageStreak = 0;
            return;
        }

        // Exiting interactive battle overlays back to Battle should respond immediately (avoid stale ESC).
        if (rawPage == DuelPage.Battle && _stablePage is DuelPage.BattleReplace or DuelPage.BattlePlacing or DuelPage.BattleAbandon)
        {
            _stablePage = rawPage;
            _pendingPage = rawPage;
            _pendingPageStreak = 0;
            return;
        }

        // Suppress single-frame Unknown flicker during battle animations.
        if (rawPage == DuelPage.Unknown && _stablePage is DuelPage.Battle or DuelPage.BattlePlacing or DuelPage.BattleReplace)
        {
            _pendingPage = rawPage;
            if (++_pendingPageStreak >= 4)
            {
                _stablePage = rawPage;
                _pendingPageStreak = 0;
            }
            return;
        }

        if (rawPage == _pendingPage)
        {
            if (++_pendingPageStreak >= 2)
            {
                _stablePage = rawPage;
                _pendingPageStreak = 0;
            }
        }
        else
        {
            _pendingPage = rawPage;
            _pendingPageStreak = 1;
        }
    }

    private void UpdateBattleState(RawBattleHud hud, TimeSpan now)
    {
        var modalDimmed = _stablePage is DuelPage.BattleReplace or DuelPage.BattleAbandon;
        var leftOccluded = modalDimmed || hud.LeftHudOccluded || now < _summonOccludedUntil;
        var rightOccluded = modalDimmed || hud.RightHudOccluded;

        if (!leftOccluded)
        {
            if (hud.PlayerHpRatio >= 0 && hud.PlayerHpRatio <= 1.0) _playerHp = hud.PlayerHpRatio;
            var rawActive = hud.PlayerActiveUnits.Count;
            var rawWait = hud.PlayerWaitingDiamonds ?? 0;
            var rawDead = hud.PlayerDeadDiamonds ?? 0;
            var totalVisible = rawActive + rawWait + rawDead;

            // Filter transient animation / dimmed partial frames where total HUD units suddenly drop below 6.
            if (!(_activeAllies.Count > 0 && totalVisible < 6))
            {
                var commitAllies = false;
                if (rawActive < _activeAllies.Count)
                {
                    if (++_allyDropStreak >= 2)
                    {
                        commitAllies = true;
                        _allyDropStreak = 0;
                    }
                }
                else
                {
                    _allyDropStreak = 0;
                    commitAllies = true;
                }

                if (commitAllies)
                {
                    var prevActiveAllies = _activeAllies;
                    var prevActiveCount = prevActiveAllies.Count;
                    if (hud.PlayerWaitingDiamonds is { } wait) _playerWaiting = Math.Clamp(wait, 0, KiboDuelLayout.DeckSize);
                    if (hud.PlayerDeadDiamonds is { } dead) _playerDead = Math.Clamp(dead, 0, KiboDuelLayout.DeckSize);

                    if (rawActive > prevActiveCount
                        && _pendingSummonCard is { } summoned
                        && _deployedAllies.Count < KiboDuelLayout.MaxActiveOnField
                        && _deployedAllies.All(c => !SameCard(c, summoned)))
                    {
                        _deployedAllies.Add(summoned);
                        _pendingSummonCard = null;
                    }
                    else if (rawActive < prevActiveCount)
                    {
                        if (rawActive == 0)
                        {
                            _deployedAllies.Clear();
                        }
                        else if (_deployedAllies.Count > rawActive)
                        {
                            var delta = prevActiveCount - rawActive;
                            var lowHpDead = prevActiveAllies
                                .Where(a => a.HpRatio < 0.35 && a.Card is not null)
                                .Select(a => a.Card!)
                                .ToList();
                            if (lowHpDead.Count == delta)
                            {
                                foreach (var deadCard in lowHpDead)
                                {
                                    var rmIdx = _deployedAllies.FindIndex(c => SameCard(c, deadCard));
                                    if (rmIdx >= 0) _deployedAllies.RemoveAt(rmIdx);
                                }
                            }
                            else
                            {
                                var surviving = DuelDeckFingerprinter.MatchActiveUnitsOptimal(
                                    hud.PlayerActiveUnits, _deployedAllies, deadRosterIndices: null, minScore: 0.0);
                                var nextDeployed = surviving.Where(c => c is not null).Select(c => c!).ToList();
                                if (nextDeployed.Count == rawActive)
                                {
                                    _deployedAllies.Clear();
                                    _deployedAllies.AddRange(nextDeployed);
                                }
                            }
                        }
                    }

                    DuelCardDescriptor?[] matchedAllies;
                    if (_deployedAllies.Count == hud.PlayerActiveUnits.Count && _deployedAllies.Count > 0)
                    {
                        matchedAllies = DuelDeckFingerprinter.MatchActiveUnitsOptimal(
                            hud.PlayerActiveUnits, _deployedAllies, deadRosterIndices: null, minScore: 0.0);
                    }
                    else
                    {
                        HashSet<int>? handExcluded = null;
                        if (_handCards.Count > 0)
                        {
                            var excluded = _handCards
                                .Where(h => h.Card is { RosterIndex: >= 0 })
                                .Select(h => h.Card!.RosterIndex)
                                .ToHashSet();
                            if (_roster.Count - excluded.Count >= hud.PlayerActiveUnits.Count)
                                handExcluded = excluded;
                        }
                        matchedAllies = DuelDeckFingerprinter.MatchActiveUnitsOptimal(
                            hud.PlayerActiveUnits, _roster, deadRosterIndices: handExcluded, minScore: 0.55);
                    }

                    var trackedAllies = new List<TrackedActiveUnit>(hud.PlayerActiveUnits.Count);
                    for (var i = 0; i < hud.PlayerActiveUnits.Count; i++)
                    {
                        var unit = hud.PlayerActiveUnits[i];
                        trackedAllies.Add(new TrackedActiveUnit(unit.SlotIndex, unit.HpRatio, matchedAllies[i], unit.PortraitSignature));
                    }
                    _activeAllies = trackedAllies;
                }
            }
        }

        if (!rightOccluded)
        {
            if (hud.EnemyHpRatio >= 0 && hud.EnemyHpRatio <= 1.0) _enemyHp = hud.EnemyHpRatio;
            if (hud.EnemyActiveUnits is { } eUnits)
            {
                var enemyTotalVisible = eUnits.Count + (hud.EnemyWaitingDiamonds ?? 0) + (hud.EnemyDeadDiamonds ?? 0);
                if (!(_activeEnemies.Count > 0 && enemyTotalVisible < 6))
                {
                    var commitEnemies = false;
                    if (eUnits.Count < _activeEnemies.Count)
                    {
                        if (++_enemyDropStreak >= 2)
                        {
                            commitEnemies = true;
                            _enemyDropStreak = 0;
                        }
                    }
                    else
                    {
                        _enemyDropStreak = 0;
                        commitEnemies = true;
                    }

                    if (commitEnemies)
                    {
                        var prevEnemyDead = _enemyDead;
                        var prevActiveEnemies = _activeEnemies;
                        if (hud.EnemyWaitingDiamonds is { } ew) _enemyWaiting = Math.Clamp(ew, 0, KiboDuelLayout.DeckSize);
                        if (hud.EnemyDeadDiamonds is { } ed)
                        {
                            _enemyDead = Math.Clamp(ed, 0, KiboDuelLayout.DeckSize);
                            if (_enemyDead > prevEnemyDead)
                            {
                                var markAll = (_enemyDead - prevEnemyDead) >= prevActiveEnemies.Count && prevActiveEnemies.Count > 0;
                                foreach (var prevUnit in prevActiveEnemies)
                                {
                                    if (prevUnit.Card is { RosterIndex: >= 0 } prevCard && (markAll || prevUnit.HpRatio < 0.40))
                                        _deadEnemyRosterIndices.Add(prevCard.RosterIndex);
                                }
                            }
                        }
                        var matchedEnemies = DuelDeckFingerprinter.MatchActiveUnitsOptimal(eUnits, _enemyRoster, _deadEnemyRosterIndices, minScore: 0.55);
                        var trackedEnemies = new List<TrackedActiveUnit>(eUnits.Count);
                        for (var i = 0; i < eUnits.Count; i++)
                        {
                            var unit = eUnits[i];
                            trackedEnemies.Add(new TrackedActiveUnit(unit.SlotIndex, unit.HpRatio, matchedEnemies[i], unit.PortraitSignature));
                        }
                        _activeEnemies = trackedEnemies;
                        _enemyActive = _activeEnemies.Count;
                    }
                }
            }
            else
            {
                if (hud.EnemyWaitingDiamonds is { } ew) _enemyWaiting = Math.Clamp(ew, 0, KiboDuelLayout.DeckSize);
                if (hud.EnemyDeadDiamonds is { } ed) _enemyDead = Math.Clamp(ed, 0, KiboDuelLayout.DeckSize);
                if (hud.EnemyActiveCount is { } enemyActive)
                    _enemyActive = Math.Clamp(enemyActive, 0, KiboDuelLayout.MaxActiveOnField);
            }
        }

        if (hud.TimerSeconds is { } timer && timer >= 0 && timer <= 600)
            _timerSeconds = timer;

        _energyTooltipOccluded = hud.EnergyTooltipOccluded;

        // Energy filtering: high-confidence drops (>= 0.85) accept immediately; rising values ALWAYS require 2 consecutive matching frames.
        if (hud.Energy is { } e && e is >= 0 and <= KiboDuelLayout.MaxEnergy && hud.EnergyConfidence >= 0.55)
        {
            if (now >= _cooldownUntil || e <= _energy)
            {
                var isRise = e > _energy;
                if (e == _energy)
                {
                    _pendingEnergy = -1;
                    _pendingEnergyStreak = 0;
                }
                else if ((!isRise && hud.EnergyConfidence >= 0.85) || (e == _pendingEnergy && ++_pendingEnergyStreak >= 2))
                {
                    _energy = e;
                    _pendingEnergy = -1;
                    _pendingEnergyStreak = 0;
                }
                else if (e != _pendingEnergy)
                {
                    _pendingEnergy = e;
                    _pendingEnergyStreak = 1;
                }
            }
        }

        if (_pendingSummonUntil != TimeSpan.MinValue)
        {
            if (now >= _pendingSummonUntil || _activeAllies.Count >= _expectedActiveCount)
            {
                _pendingSummonUntil = TimeSpan.MinValue;
            }
            else if (now >= _cooldownUntil && _energy >= _preDeployEnergy)
            {
                // Deploy did not consume energy; allow a clean retry immediately.
                _pendingSummonUntil = TimeSpan.MinValue;
            }
        }

        // Preserve last reliable hand cards during leftHudOccluded when waiting diamonds are unavailable.
        if (!leftOccluded || _handCards.Count == 0 || hud.PlayerWaitingDiamonds is not null)
        {
            var hand = new List<TrackedHandCard>(hud.HandCards.Count);
            foreach (var rawCard in hud.HandCards)
            {
                var matched = DuelDeckFingerprinter.MatchBest(rawCard.PortraitSignature, _roster, minSimilarity: 0.50);
                hand.Add(new TrackedHandCard(rawCard.HandIndex, rawCard.Center, rawCard.IsRecommended, matched, rawCard.PortraitSignature));
            }
            _handCards = hand;
            if (!hud.HandTooltipVisible && (hand.Count == 1 || hand.Any(c => c.Card is not null)))
                _handRecheckPending = false;
        }

        // Map replace slots (live! reflects mid-replace deaths immediately; prefer active-slot identity over circular patch).
        var replacePool = _deployedAllies.Count > 0 ? _deployedAllies : _roster;
        var replace = new List<TrackedReplaceSlot>(hud.ReplaceSlots.Count);
        foreach (var slot in hud.ReplaceSlots)
        {
            var fromActive = slot.SlotNumber >= 1 && slot.SlotNumber <= _activeAllies.Count
                ? _activeAllies[slot.SlotNumber - 1].Card
                : null;
            var matched = fromActive ?? DuelDeckFingerprinter.MatchBest(slot.PortraitSignature, replacePool, minSimilarity: 0.48);
            replace.Add(new TrackedReplaceSlot(slot.SlotNumber, slot.Center, slot.HpRatio, matched));
        }
        _replaceSlots = replace;
    }

    private void MergeRosterFromStarter(RawStarterInfo starter)
    {
        if (starter.Cards.Count == 0) return;
        var prevByName = _roster
            .Where(c => c.NormalizedName.Length > 0 && c.Cost is not null)
            .GroupBy(c => c.NormalizedName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Cost, StringComparer.Ordinal);
        _roster.Clear();
        for (var i = 0; i < starter.Cards.Count; i++)
        {
            var c = starter.Cards[i].Card;
            var cost = c.Cost ?? (c.NormalizedName.Length > 0 && prevByName.TryGetValue(c.NormalizedName, out var prevCost) ? prevCost : null);
            _roster.Add(c with { RosterIndex = i, Cost = cost });
        }
    }

    private void MergeRosterFromEditor(RawEditorInfo editor)
    {
        var occupied = editor.RightSlots.Where(s => s.Occupied).ToList();
        if (occupied.Count == 0) return;
        if (_roster.Count == 0 || occupied.Count >= _roster.Count)
        {
            _roster.Clear();
            foreach (var slot in occupied)
            {
                _roster.Add(new DuelCardDescriptor(
                    Name: slot.Name,
                    Level: slot.Level,
                    Cost: slot.Cost,
                    IsTrial: slot.IsTrial,
                    PortraitSignature: slot.PortraitSignature,
                    RosterIndex: slot.SlotIndex));
            }
        }
    }

    private static bool SameCard(DuelCardDescriptor a, DuelCardDescriptor b)
    {
        if (a.RosterIndex >= 0 && b.RosterIndex >= 0) return a.RosterIndex == b.RosterIndex;
        var na = a.NormalizedName;
        var nb = b.NormalizedName;
        return na.Length > 0 && string.Equals(na, nb, StringComparison.Ordinal);
    }

    private void ResetBattleTransients()
    {
        _playerHp = 1.0;
        _enemyHp = 1.0;
        _timerSeconds = null;
        _energy = 0;
        _pendingEnergy = -1;
        _pendingEnergyStreak = 0;
        _playerWaiting = KiboDuelLayout.DeckSize - 1;
        _playerDead = 0;
        _enemyActive = 1;
        _enemyWaiting = KiboDuelLayout.DeckSize - 1;
        _enemyDead = 0;
        _deadEnemyRosterIndices.Clear();
        _activeAllies = [];
        _activeEnemies = [];
        _deployedAllies.Clear();
        if (_selectedStarterCard is not null) _deployedAllies.Add(_selectedStarterCard);
        _pendingSummonCard = null;
        _handCards = [];
        _replaceSlots = [];
        _replaceEmptyStreak = 0;
        _energyTooltipOccluded = false;
        _handRecheckPending = false;
        _allyDropStreak = 0;
        _enemyDropStreak = 0;
        _cooldownUntil = TimeSpan.MinValue;
        _summonOccludedUntil = TimeSpan.MinValue;
        _deployPendingUntil = TimeSpan.MinValue;
        _pendingSummonUntil = TimeSpan.MinValue;
        _expectedActiveCount = 0;
        _preDeployEnergy = 0;
        _pendingDeployCard = null;
        _pendingDeployZone = null;
        _lastDeployCard = null;
        _lastDeployAt = TimeSpan.MinValue;
        _lastDeploySpeculativeEnergySpent = false;
    }
}
