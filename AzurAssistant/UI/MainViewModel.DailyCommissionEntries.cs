using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using AzurAssistant.Features.Commissions;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    private ObservableCollection<DailyCommissionRow>? _dailyEntryRows;
    public ObservableCollection<DailyCommissionRow> DailyEntryRows => _dailyEntryRows ??=
        new ObservableCollection<DailyCommissionRow>(CommissionOptions.DailyEntries
            .Select(entry => new DailyCommissionRow(entry, DailyEntriesChanged)));

    internal void AddDailyEntry()
    {
        DailyEntryRows.Add(new(new DailyCommissionEntry { Enabled = false }, DailyEntriesChanged));
        DailyEntriesChanged();
    }

    internal void RemoveDailyEntry(DailyCommissionRow row)
    {
        if (DailyEntryRows.Remove(row)) DailyEntriesChanged();
    }

    internal void MoveDailyEntry(DailyCommissionRow row, int delta)
    {
        var index = DailyEntryRows.IndexOf(row);
        if (index < 0 || index + delta < 0 || index + delta >= DailyEntryRows.Count) return;
        DailyEntryRows.Move(index, index + delta);
        DailyEntriesChanged();
    }

    private void DailyEntriesChanged()
    {
        _commissionDraft = CommissionOptions with { DailyEntries = DailyEntryRows.Select(row => row.Entry).ToArray() };
        _commissionError = null;
        CommissionNote = "委托设置尚未保存；运行中的任务保持原设置";
        Notify(nameof(CommissionNote));
        Notify(nameof(CommissionError));
    }

    public sealed class DailyCommissionRow(DailyCommissionEntry entry, Action changed) : INotifyPropertyChanged
    {
        internal DailyCommissionEntry Entry { get; private set; } = entry;
        private string? _category;
        private string? _limit;
        public event PropertyChangedEventHandler? PropertyChanged;
        public IReadOnlyList<string> Categories => DailyCategories;
        public string Category
        {
            get => _category ?? DailyChoices().FirstOrDefault(choice => choice.Name == Entry.Dungeon)?.Category ?? "";
            set
            {
                if (!Categories.Contains(value) || value == Category) return;
                _category = value;
                Update(Entry with { Dungeon = "" });
            }
        }
        public IReadOnlyList<string> Dungeons => DailyNamesByCategory.GetValueOrDefault(Category) ?? [];
        public IReadOnlyList<int> Difficulties => DailyTiers.GetValueOrDefault(Dungeon) ?? [];
        public bool Enabled { get => Entry.Enabled; set => Update(Entry with { Enabled = value }); }
        public string Dungeon
        {
            get => Entry.Dungeon;
            set
            {
                if (value is null || !Dungeons.Contains(value) || value == Dungeon) return;
                var tiers = DailyTiers[value];
                Update(Entry with { Dungeon = value, Difficulty = Math.Clamp(Entry.Difficulty, tiers[0], tiers[^1]) });
            }
        }
        public int Difficulty
        {
            get => Entry.Difficulty;
            set { if (Difficulties.Contains(value)) Update(Entry with { Difficulty = value }); }
        }
        public string Team { get => Entry.TeamName; set => Update(Entry with { TeamName = value ?? "" }); }
        public bool LimitEnabled { get => Entry.ClaimLimitEnabled; set => Update(Entry with { ClaimLimitEnabled = value }); }
        public string LimitText
        {
            get => _limit ?? Entry.ClaimLimit.ToString(CultureInfo.InvariantCulture);
            set
            {
                _limit = value;
                var count = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                Update(Entry with { ClaimLimit = count });
            }
        }

        private static IReadOnlyList<DungeonChoice> DailyChoices() => Features.Commissions.CommissionOptions.DailyChoices;

        private void Update(DailyCommissionEntry next)
        {
            if (next == Entry) return;
            Entry = next;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            changed();
        }
    }
}
