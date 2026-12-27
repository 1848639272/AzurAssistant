using System.ComponentModel;
using AzurAssistant.Features.HomeCenter;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    private IReadOnlyList<HomeOrderGoodChoice>? _homeOrderForbiddenChoices;

    public bool HomeOrderBoard
    {
        get => Settings.HomeOrderBoard;
        set => SaveSettings(Settings with { HomeOrderBoard = value });
    }

    public bool HomeOrderRefreshInsufficient
    {
        get => Settings.HomeOrderRefreshInsufficient;
        set => SaveSettings(Settings with { HomeOrderRefreshInsufficient = value });
    }

    public bool HomeOrderAmount50000
    {
        get => Settings.HomeOrderMinAmount == 50000;
        set { if (value) SaveSettings(Settings with { HomeOrderMinAmount = 50000 }); }
    }

    public bool HomeOrderAmount160000
    {
        get => Settings.HomeOrderMinAmount == 160000;
        set { if (value) SaveSettings(Settings with { HomeOrderMinAmount = 160000 }); }
    }

    public bool HomeOrderAmount260000
    {
        get => Settings.HomeOrderMinAmount == 260000;
        set { if (value) SaveSettings(Settings with { HomeOrderMinAmount = 260000 }); }
    }

    public IReadOnlyList<HomeOrderGoodChoice> HomeOrderForbiddenChoices =>
        _homeOrderForbiddenChoices ??= OrderBoardGoods.ForOrderType(OrderBoardGoods.Advanced)
            .Select(good => new HomeOrderGoodChoice(this, good)).ToArray();

    public sealed class HomeOrderGoodChoice : INotifyPropertyChanged
    {
        private readonly MainViewModel _owner;
        private readonly OrderBoardGood _good;

        internal HomeOrderGoodChoice(MainViewModel owner, OrderBoardGood good)
        {
            _owner = owner;
            _good = good;
        }

        public string OrderType => _good.OrderType;
        public string Name => _good.Name;

        public bool Selected
        {
            get => _owner.Settings.HomeOrderForbiddenGoods.TryGetValue(_good.OrderType, out var goods)
                && goods.Contains(_good.Name, StringComparer.Ordinal);
            set
            {
                if (Selected == value) return;
                var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (var (type, goods) in _owner.Settings.HomeOrderForbiddenGoods) map[type] = [.. goods];
                var names = map.TryGetValue(_good.OrderType, out var current)
                    ? current.ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                if (value) names.Add(_good.Name); else names.Remove(_good.Name);
                map[_good.OrderType] = names.Order(StringComparer.Ordinal).ToArray();
                _owner.SaveSettings(_owner.Settings with { HomeOrderForbiddenGoods = map });
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
