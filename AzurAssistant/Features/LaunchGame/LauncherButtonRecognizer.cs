using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.LaunchGame;

public sealed class LauncherButtonRecognizer(PpOcrReader reader)
{
    public async Task<ClientPoint?> FindAsync(FrameSnapshot frame, CancellationToken token) =>
        (await FindButtonAsync(frame, token))?.Point;

    internal async Task<ClientPoint?> FindUpdateAsync(FrameSnapshot frame, CancellationToken token)
    {
        // 只接受官方启动器自身的双按钮更新框，不能按游戏资源下载或公告中的“更新”文字行动。
        int X(int x) => (int)Math.Round(x * frame.Width / 1920.0);
        int Y(int y) => (int)Math.Round(y * frame.Height / 1158.0);
        bool Blue(int x)
        {
            var pixel = frame.Pixels.Span.Slice(Y(795) * frame.Stride + X(x) * 4, 3);
            return pixel[0] >= 160 && pixel[1] >= 120 && pixel[0] - pixel[2] >= 80;
        }
        if (frame.Width < 480 || frame.Height < 290 || !Blue(1206) || !Blue(1346)) return null;
        var scale = frame.Width < 1600 ? 2 : 1;
        var actions = await reader.ReadAsync(frame, token, new PixelRegion(X(930), Y(724), X(471), Y(136)), scale);
        ClientPoint? Label(IEnumerable<TextRegion> lines, string text, int x, int y)
        {
            var matches = lines.Where(line => line.Confidence >= 0.85 &&
                string.Concat(line.Text.Where(c => !char.IsWhiteSpace(c))) == text).ToArray();
            if (matches.Length != 1) return null;
            var line = matches[0];
            var center = new ClientPoint((int)Math.Round(line.X + line.Width / 2), (int)Math.Round(line.Y + line.Height / 2));
            return Math.Abs(center.X - X(x)) <= X(36) && Math.Abs(center.Y - Y(y)) <= Y(18) ? center : null;
        }
        if (Label(actions, "退出启动器", 1062, 795) is null ||
            Label(actions, "立即更新", 1272, 795) is not { } update) return null;
        var title = await reader.ReadAsync(frame, token, new PixelRegion(X(525), Y(375), X(250), Y(103)), scale);
        return Label(title, "更新提示", 618, 426) is not null ? update : null;
    }

    internal async Task<(ClientPoint Point, bool Hovered)?> FindButtonAsync(FrameSnapshot frame, CancellationToken token)
    {
        var area = new PixelRegion(frame.Width * 68 / 100, frame.Height * 80 / 100,
            frame.Width * 24 / 100, frame.Height * 15 / 100);
        var lines = await reader.ReadAsync(frame, token, area, frame.Width < 1600 ? 2 : 1);
        var matches = lines.Where(line => line.Confidence >= 0.85
            && string.Concat(line.Text.Where(c => !char.IsWhiteSpace(c))) == "启动游戏").ToArray();
        if (matches.Length != 1) return null;
        var label = matches[0];
        var center = new ClientPoint((int)Math.Round(label.X + label.Width / 2), (int)Math.Round(label.Y + label.Height / 2));
        // 蓝色按钮在文字左右均留有内边距，可排除灰色禁用态及弹窗正文。
        if (BlueAt((int)label.X - 4) && BlueAt((int)(label.X + label.Width) + 4)) return (center, false);

        // 悬停时背景和字色反转。文字左右必须是深灰色，左侧还应有蓝色圆盘和深色播放符号。
        var radius = frame.Width * 0.017;
        var iconX = label.X - frame.Width * 0.044;
        var iconY = center.Y;
        if (radius < 5 || label.Width < 2.8 * radius || label.Width > 5.2 * radius
            || label.Height < 0.7 * radius || label.Height > 1.9 * radius) return null;
        if (!HasColor(label.X - radius, label.Y, radius * 0.8, label.Height, false, 0.85)
            || !HasColor(label.X + label.Width + radius * 0.2, label.Y, radius * 0.8, label.Height, false, 0.85)
            || !HasColor(label.X, label.Y, label.Width, label.Height, true, 0.13)) return null;

        // 内环应为亮蓝色，圆盘四角与中心留白处应露出背景，排除灰化按钮、实心色块和无图标的说明文字。
        for (var i = 0; i < 8; i++)
        {
            var angle = i * Math.PI / 4;
            if (!Patch(0.69 * Math.Cos(angle), 0.69 * Math.Sin(angle), true)) return null;
            if (i % 2 == 1 && !Patch(Math.Sign(Math.Cos(angle)) * 0.91, Math.Sign(Math.Sin(angle)) * 0.91, false)) return null;
        }
        return Patch(-0.06, 0, false) ? (center, true) : null;

        bool Patch(double dx, double dy, bool blue) =>
            HasColor(iconX + (dx - 0.1) * radius, iconY + (dy - 0.1) * radius, 0.2 * radius, 0.2 * radius, blue, 0.70);

        bool HasColor(double left, double top, double width, double height, bool blue, double required)
        {
            int x0 = (int)Math.Floor(left), y0 = (int)Math.Floor(top);
            int x1 = (int)Math.Ceiling(left + width), y1 = (int)Math.Ceiling(top + height);
            if (x0 < 0 || y0 < 0 || x1 > frame.Width || y1 > frame.Height || x0 >= x1 || y0 >= y1) return false;
            var pixels = frame.Pixels.Span;
            var count = 0;
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                var offset = y * frame.Stride + x * 4;
                int b = pixels[offset], g = pixels[offset + 1], r = pixels[offset + 2];
                if (blue ? b >= 155 && g >= 110 && b - r >= 85 && g - r >= 50 && b - g >= 10
                         : g is >= 26 and <= 89 && Math.Abs(r - g) <= 13 && Math.Abs(b - g) <= 13) count++;
            }
            return count >= required * (x1 - x0) * (y1 - y0);
        }

        bool BlueAt(int x)
        {
            if ((uint)x >= frame.Width || (uint)center.Y >= frame.Height) return false;
            var pixel = frame.Pixels.Span.Slice(center.Y * frame.Stride + x * 4, 3);
            return pixel[0] >= 160 && pixel[1] >= 95 && pixel[0] - pixel[2] >= 80;
        }
    }
}
