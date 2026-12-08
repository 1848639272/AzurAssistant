using System.ComponentModel;
using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    public bool HomeBuySeeds { get => Settings.HomeBuySeeds; set => SaveSettings(Settings with { HomeBuySeeds = value }); }
    public IReadOnlyList<HomeSeedChoice> HomeSeedChoices => HomeSeed.Choices.Select(seed => new HomeSeedChoice(this, seed)).ToArray();

    public sealed class HomeSeedChoice : INotifyPropertyChanged
    {
        private readonly MainViewModel _owner;
        private readonly HomeSeed _seed;
        internal HomeSeedChoice(MainViewModel owner, HomeSeed seed) { _owner = owner; _seed = seed; }
        public string Name => _seed.Name;
        public bool Selected
        {
            get => (_owner.Settings.HomeSeedsToBuy ?? []).Contains(_seed.Id, StringComparer.Ordinal);
            set
            {
                if (Selected == value) return;
                var seeds = (_owner.Settings.HomeSeedsToBuy ?? []).ToHashSet(StringComparer.Ordinal);
                if (value) seeds.Add(_seed.Id);
                else seeds.Remove(_seed.Id);
                _owner.SaveSettings(_owner.Settings with { HomeSeedsToBuy = [.. seeds] });
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
