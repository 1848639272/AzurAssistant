using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows;
using System.Windows.Navigation;

namespace AzurAssistant.UI;

internal enum NoticePage { Usage, Release }

public partial class VersionNotesWindow : Window
{
    internal VersionNotesWindow(Window owner, bool darkMode, NoticePage page)
    {
        InitializeComponent();
        Owner = owner;
        ThemePalette.Apply(this, darkMode);
        if (page == NoticePage.Release) ShowReleaseNotes();
    }

    private void ShowReleaseNotes()
    {
        Title = "蔚蓝助手 · 版本更新说明";
        AcknowledgeButton.Content = "关闭";
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 48);
        SizeToContent = SizeToContent.Height;
        NoticeContent.Children.Clear();
        string[] lines;
        try
        {
            lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "release-notes.txt"));
            if (lines.Length < 2) throw new InvalidDataException();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            NoticeContent.Children.Add(new TextBlock { Text = "无法读取此安装版本的更新说明。" });
            return;
        }
        NoticeContent.Children.Add(new TextBlock { Text = lines[0], FontSize = 20, FontWeight = FontWeights.Bold, LineHeight = 30 });
        foreach (var line in lines.Skip(1).Where(line => !string.IsNullOrWhiteSpace(line)))
        {
            var bullet = line.StartsWith("- ", StringComparison.Ordinal);
            var paragraph = new TextBlock();
            var segments = (bullet ? line[2..] : line).Split("**", StringSplitOptions.None);
            for (var i = 0; i < segments.Length; i++)
            {
                var run = new Run(segments[i]);
                paragraph.Inlines.Add(i % 2 == 0 || i == segments.Length - 1 ? (Inline)run : new Bold(run));
            }
            if (bullet)
            {
                var row = new DockPanel();
                row.Children.Add(new TextBlock { Text = "•", Width = 18 });
                row.Children.Add(paragraph);
                NoticeContent.Children.Add(row);
            }
            else NoticeContent.Children.Add(paragraph);
        }
    }

    private void Acknowledge(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OpenProject(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            MessageBox.Show(this, "无法打开默认浏览器。项目地址为 " + e.Uri.AbsoluteUri, Title);
        }
    }
}
