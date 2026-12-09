using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Baton.App;
using Baton.App.Services;
using Baton.App.ViewModels;
using Baton.App.Views;
using Baton.Core;
using Baton.Core.Grabber;
using Baton.Core.PostDownload;
using Microsoft.Data.Sqlite;

namespace Baton.UiTests;

/// <summary>
/// The main window's list at its default column widths, in every language of the app and for every text the Status
/// column can show: no cell text and no header may be cut, and the Status cell trims with an ellipsis and carries the whole
/// text as its tooltip (a saved column width wins over the default, so a narrow column must still be readable).
/// The window gallery skips DataGrids and cannot make a row "waiting for a free connection" (a flag of the running job), so this
/// test fills the list itself.
/// </summary>
public sealed class StatusColumnTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dm-uitests", "status-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static DownloadItemViewModel Row(string name, DownloadStatus status, string? error = null, int connections = 0, bool waiting = false, PostCheck? check = null) =>
        new(new DownloadSnapshot(Math.Abs(name.GetHashCode()), "https://downloads.example.com/files/" + name, name, @"C:\Temp", null, 100_000_000, 40_000_000,
            status, error, connections, 0, true, new DateTime(2026, 10, 21, 10, 0, 0, DateTimeKind.Utc), Check: check, WaitingForConnection: waiting), "General", "Main queue");

    /// <summary>One row for every text <see cref="DownloadItemViewModel.StatusText"/> can return.</summary>
    private static List<DownloadItemViewModel> AllStates() =>
    [
        Row("queued.bin", DownloadStatus.Queued),
        Row("retry.bin", DownloadStatus.Queued, error: "Attempt 1 failed"),
        Row("waiting.bin", DownloadStatus.Downloading, waiting: true),
        Row("connecting.bin", DownloadStatus.Downloading),
        Row("running.bin", DownloadStatus.Downloading, connections: 4),
        Row("paused.bin", DownloadStatus.Paused),
        Row("done.bin", DownloadStatus.Completed),
        Row("note.bin", DownloadStatus.Completed, error: "ffmpeg missing"),
        Row("checking.bin", DownloadStatus.Completed, check: new PostCheck { Pending = true }),
        Row("problem.bin", DownloadStatus.Completed, check: new PostCheck { HashAlgorithm = "SHA256", ExpectedHash = "aa", ComputedHash = "bb" }),
        Row("failed.bin", DownloadStatus.Failed, error: "Refused"),
    ];

    /// <summary>The list's width and height in the main window at its default size (measured: 1014 x 444 DIPs).</summary>
    private const double ListWidth = 1014, ListHeight = 444;

    /// <summary>Rows whose text is too long for the default column in some language (see the test).</summary>
    private static readonly HashSet<string> Long = ["waiting.bin", "note.bin", "checking.bin", "problem.bin"];

    [Fact]
    public void EveryStatusText_AndEveryHeader_FitsTheDefaultColumns_InEveryLanguage()
    {
        var problems = new List<string>();
        var tooltips = new List<string>();
        Run(() =>
        {
            foreach (var language in UiLanguage.Available)
            {
                Localizer.Apply(language);
                using var s = Open();
                var window = new MainWindow(s.Vm, () => Task.CompletedTask, () => false)
                {
                    Left = -32000, Top = -32000, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false,
                };
                var rows = AllStates();
                try
                {
                    window.Show();
                    var grid = (DataGrid)window.FindName("Grid");
                    // The size the list has in a window of 1280 x 640 on a large screen. Windows does not let a window grow past the screen, so on a
                    // small one (a CI runner: 1024 px) the columns would be squeezed far more: the list gets its size here, whatever the screen.
                    grid.Width = ListWidth;
                    grid.Height = ListHeight;
                    grid.ItemsSource = rows;
                    Pump();
                    window.UpdateLayout();
                    Pump();

                    var status = grid.Columns.Single(c => c.SortMemberPath == "StatusSort");
                    foreach (var cell in Visuals<DataGridCell>(grid).Where(c => c.Column == status))
                    {
                        var item = (DownloadItemViewModel)cell.DataContext;
                        var block = Visuals<TextBlock>(cell).Single();
                        // The column is what the grid made of it at the window's default size (it squeezes columns that do not fit).
                        var has = cell.ActualWidth - cell.Padding.Left - cell.Padding.Right - block.Margin.Left - block.Margin.Right;
                        var needed = Needed(block);
                        // The long texts of rare states are trimmed and read whole in the tooltip; the others must fit.
                        if (needed > has + 1 && !Long.Contains(item.Name))
                            problems.Add($"{language}: \"{block.Text}\" needs {needed:0} px, the column has {has:0}");
                        if (block.TextTrimming == TextTrimming.None)
                            problems.Add($"{language}: the Status cell does not trim with an ellipsis");
                        if (!Equals(block.ToolTip, item.StatusToolTip) || item.StatusToolTip.Length == 0)
                            tooltips.Add($"{language}: the tooltip of \"{block.Text}\" is \"{block.ToolTip}\", not \"{item.StatusToolTip}\"");
                    }
                    foreach (var header in Visuals<System.Windows.Controls.Primitives.DataGridColumnHeader>(grid).Where(h => h.Column is not null && h.Visibility == Visibility.Visible))
                    {
                        foreach (var block in Visuals<TextBlock>(header).Where(b => b.Text.Length > 0 && b.ActualWidth > 0))
                        {
                            // The header's content presenter is what clips the text (the sort arrow and the margins take the rest).
                            var has = ((FrameworkElement)VisualTreeHelper.GetParent(block)).ActualWidth;
                            var needed = Needed(block);
                            if (needed > has + 1)
                                problems.Add($"{language}: the header \"{block.Text}\" needs {needed:0} px, the column has {has:0}");
                        }
                    }
                }
                finally
                {
                    window.Close();
                }
            }
        });
        Assert.True(problems.Count == 0, "cut texts:\n" + string.Join("\n", problems.Distinct()));
        Assert.True(tooltips.Count == 0, "tooltips:\n" + string.Join("\n", tooltips));
    }

    [Fact]
    public void TheStatusTooltip_IsTheStatusAndTheNoteOfTheRow()
    {
        Localizer.Apply("en");
        var waiting = Row("w.bin", DownloadStatus.Downloading, waiting: true);
        Assert.Equal(waiting.StatusText, waiting.StatusToolTip);
        var failed = Row("f.bin", DownloadStatus.Failed, error: "Refused by the server");
        Assert.Contains(failed.StatusText, failed.StatusToolTip);
        Assert.Contains("Refused by the server", failed.StatusToolTip);
    }

    /// <summary>The width a text block needs for its whole text, padding included.</summary>
    private static double Needed(TextBlock text)
    {
        var formatted = new FormattedText(text.Text, CultureInfo.CurrentUICulture, text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), text.FontSize, Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace + text.Padding.Left + text.Padding.Right;
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var inner in Visuals<T>(child))
                yield return inner;
        }
    }

    private sealed record Setup(MainViewModel Vm, DownloadService Service, DownloadStore Store) : IDisposable
    {
        public void Dispose()
        {
            Vm.Stop();
            Task.Run(() => Service.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            Store.Dispose();
        }
    }

    private Setup Open()
    {
        Directory.CreateDirectory(_dir);
        var store = new DownloadStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db"));
        var service = new DownloadService(store, autoTick: false);
        var dialogs = System.Reflection.DispatchProxy.Create<IDialogService, MainListCommandsTests.Fake<IDialogService>>();
        var shell = System.Reflection.DispatchProxy.Create<IShellService, MainListCommandsTests.Fake<IShellService>>();
        var startup = System.Reflection.DispatchProxy.Create<IStartupService, MainListCommandsTests.Fake<IStartupService>>();
        var vm = new MainViewModel(service, store, dialogs, shell, startup, new GrabberUi(new GrabberService(service, store), service, dialogs, shell));
        vm.Refresh();
        return new Setup(vm, service, store);
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>On the shared STA thread, with the app's resources as App.xaml merges them.</summary>
    private static void Run(Action test) => UiApplication.Run(() =>
    {
        var app = Application.Current;
        app.Resources.MergedDictionaries.Clear();
        foreach (var name in new[] { "Light", "Controls" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/Baton;component/Themes/{name}.xaml") });
        new ThemeService(app).Apply(AppTheme.Light);
        try
        {
            test();
        }
        finally
        {
            Localizer.Apply("it");
            app.ThemeMode = ThemeMode.None;
            app.Resources = new ResourceDictionary();
        }
    });
}
