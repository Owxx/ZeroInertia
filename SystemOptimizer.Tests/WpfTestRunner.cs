using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace SystemOptimizer.Tests;

internal static class WpfTestRunner
{
    private static readonly object InitLock = new();
    private static Dispatcher? _dispatcher;

    public static void Run(Action action)
    {
        Dispatcher dispatcher = EnsureDispatcher();
        Exception? failure = null;
        dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        if (failure != null)
        {
            throw new AssertFailedException($"WPF UI verification failed: {failure}", failure);
        }
    }

    private static Dispatcher EnsureDispatcher()
    {
        lock (InitLock)
        {
            if (_dispatcher != null && !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                return _dispatcher;
            }

            using var ready = new ManualResetEventSlim(false);
            Exception? initError = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (Application.Current == null)
                    {
                        SystemOptimizer.App.SuppressStartupForTests = true;
                        var app = new SystemOptimizer.App
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown
                        };
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Tokens.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Icons.xaml", UriKind.Absolute)
                        });
                        app.Resources.MergedDictionaries.Add(new ResourceDictionary
                        {
                            Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/Typography.xaml", UriKind.Absolute)
                        });
                    }
                    _dispatcher = Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex)
                {
                    initError = ex;
                }
                finally
                {
                    ready.Set();
                }

                if (initError == null)
                {
                    Dispatcher.Run();
                }
            })
            {
                IsBackground = true,
                Name = "ZeroInertia-WpfTestRunner"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();

            if (initError != null || _dispatcher == null)
            {
                throw new AssertFailedException($"Failed to start WPF STA runner: {initError}");
            }

            return _dispatcher;
        }
    }
}
