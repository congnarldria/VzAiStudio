using System.Windows;
using System.Windows.Threading;
using VzAiStudio.Tests.TestSupport;

namespace VzAiStudio.Tests;

public sealed class WpfTestHostTests
{
    [Fact]
    public void ConsecutiveCases_CleanUpWindowsAndResources_EvenAfterFailure()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Dispatcher? firstDispatcher = null;
        var closed = false;
        WpfTestHost.Run(() =>
        {
            Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            firstDispatcher = Dispatcher.CurrentDispatcher;
            Assert.Same(firstDispatcher, Application.Current!.Dispatcher);
            var window = new Window { Width = 100, Height = 100, ShowInTaskbar = false, ShowActivated = false };
            window.Closed += (_, _) => closed = true;
            window.Show();
            Application.Current.Resources["WpfTestHostTests.Temporary"] = "first";
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary());
        });
        Assert.True(closed);

        var expected = new InvalidOperationException("測試用例外");
        var failureClosed = false;
        var actual = Assert.Throws<InvalidOperationException>(() => WpfTestHost.Run(() =>
        {
            var window = new Window { Width = 100, Height = 100, ShowInTaskbar = false, ShowActivated = false };
            window.Closed += (_, _) => failureClosed = true;
            window.Show();
            throw expected;
        }));
        Assert.Same(expected, actual);
        Assert.True(failureClosed);

        WpfTestHost.Run(() =>
        {
            Assert.Same(firstDispatcher, Dispatcher.CurrentDispatcher);
            Assert.False(Dispatcher.CurrentDispatcher.HasShutdownStarted);
            Assert.Empty(Application.Current!.Windows.Cast<Window>());
            Assert.False(Application.Current.Resources.Contains("WpfTestHostTests.Temporary"));
            Assert.Empty(Application.Current.Resources.MergedDictionaries);
            WpfTestHost.Pump();
        });
    }
}
