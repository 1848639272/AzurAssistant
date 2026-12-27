using AzurAssistant.Contracts;
using AzurAssistant.Game.Navigation;
using AzurAssistant.Game.Ui;
using AzurAssistant.Runtime;
using AzurAssistant.Vision;

namespace AzurAssistant.UI;

public sealed partial class MainViewModel
{
    internal string MapRoutesDirectory => routesDirectory ?? System.IO.Path.Combine(AssistantPaths.Current.LibraryDirectory, "routes");
    internal CapturePreviewService Preview => preview;
    private readonly MapReader _mapReader = new();
    internal INavigationRecognizer MapNavigation => _mapReader;
    internal Task StopMapNavigationAsync() => _mapReader.StopAsync();

    // Keep map localization separate from task navigation. Initialize on the polling worker.
    private sealed class MapReader : INavigationRecognizer
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly PpOcrReader _ocr = new();
        private readonly Lazy<NavigationRecognizer> _reader;
        private volatile bool _stopped;

        public MapReader()
        {
            _reader = new(() => new NavigationRecognizer(new DailyUiRecognizer(
                new TemplateCatalog(System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "daily")),
                new WorldHudReader(_ocr)), _ocr));
        }

        public NavigationLayout Layout => _reader.Value.Layout;
        public Task<NavigationObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token) =>
            ObserveMinimapAsync(frame, token);

        public async Task<NavigationObservation> ObserveMinimapAsync(FrameSnapshot frame, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_stopped) throw new OperationCanceledException();
                return await _reader.Value.ObserveMinimapAsync(frame, token).ConfigureAwait(false);
            }
            finally { _gate.Release(); }
        }

        internal async Task StopAsync()
        {
            if (_stopped) return;
            _stopped = true;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_reader.IsValueCreated) _reader.Value.Dispose();
                _ocr.Dispose();
            }
            finally { _gate.Release(); }
        }
    }
}
