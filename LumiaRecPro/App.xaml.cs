using System;
using System.Runtime.CompilerServices;
using LumiaRecPro.Models;
using LumiaRecPro.Services;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation.Metadata;
using Windows.Storage;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

namespace LumiaRecPro
{
    public sealed partial class App : Application
    {
        public static string PendingToastArgument { get; set; }

        public App()
        {
            this.InitializeComponent();
            if (PlatformHelper.IsXbox &&
                ApiInformation.IsPropertyPresent("Windows.UI.Xaml.Application", "RequiresPointerMode"))
            {
                EnableXboxControllerFocusModeNoInline();
            }
            this.Suspending += OnSuspending;
            this.Resuming += OnResuming;
            this.UnhandledException += OnUnhandledException;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void EnableXboxControllerFocusModeNoInline()
        {
            try
            {
                this.RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
            }
            catch
            {
                // Ignore if unavailable on older builds.
            }
        }

        private async void OnResuming(object sender, object e)
        {
            try
            {
                if (RecordingSessionManager.Instance.State == RecorderState.Recording)
                {
                    RecordingSessionManager.Instance.ForceTelemetryRefresh();
                }
                else
                {
                    await RecordingSessionManager.Instance.TryReattachActiveSessionAsync();
                }
            }
            catch
            {
                // Ignore resume refresh errors.
            }
        }

        private void OnUnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            try
            {
                e.Handled = true;
                string detail = e.Exception != null ? e.Exception.ToString() : (e.Message ?? "Unknown exception");
                AppLogger.Error("UnhandledException: " + detail);
                SaveCrashLogAsync(detail);
            }
            catch
            {
                // Ignore secondary exception inside unhandled exception handler.
            }
        }

        private static async void SaveCrashLogAsync(string text)
        {
            try
            {
                StorageFile file = await ApplicationData.Current.LocalFolder.CreateFileAsync(
                    "last_crash.txt",
                    CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(file, DateTime.Now.ToString("O") + "\r\n" + (text ?? string.Empty));
            }
            catch
            {
                // Ignore storage write errors on crash.
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            EnsureRootFrameAndShow(e != null ? e.Arguments : string.Empty);
        }

        protected override void OnActivated(IActivatedEventArgs args)
        {
            string activationArg = string.Empty;
            if (args != null && args.Kind == ActivationKind.ToastNotification)
            {
                var toastArgs = args as ToastNotificationActivatedEventArgs;
                if (toastArgs != null)
                {
                    activationArg = toastArgs.Argument ?? string.Empty;
                }
            }

            EnsureRootFrameAndShow(activationArg);
        }

        private void EnsureRootFrameAndShow(string activationArg)
        {
            Frame rootFrame = Window.Current.Content as Frame;
            if (rootFrame == null)
            {
                rootFrame = new Frame();
                rootFrame.NavigationFailed += OnNavigationFailed;
                Window.Current.Content = rootFrame;
                ConfigureDeviceChrome();
            }

            if (!string.IsNullOrEmpty(activationArg))
            {
                PendingToastArgument = activationArg;
            }

            if (rootFrame.Content == null)
            {
                try
                {
                    rootFrame.Navigate(typeof(MainPage), activationArg);
                }
                catch (Exception ex)
                {
                    string detail = ex.ToString();
                    AppLogger.Error("Startup Navigate failed: " + detail);
                    SaveCrashLogAsync(detail);
                    ShowStartupDiagnosticScreen(detail);
                }
            }
            else if (!string.IsNullOrEmpty(activationArg))
            {
                var mainPage = rootFrame.Content as MainPage;
                if (mainPage != null)
                {
                    PendingToastArgument = null;
                    mainPage.HandleToastAction(activationArg);
                }
            }

            Window.Current.Activate();
        }

        private static void ShowStartupDiagnosticScreen(string errorDetail)
        {
            var tb = new TextBlock
            {
                Text = "Ошибка запуска LumiaRec Pro:\n\n" + (errorDetail ?? "Неизвестная ошибка"),
                Foreground = new SolidColorBrush(Colors.White),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(16)
            };

            var sv = new ScrollViewer
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 9, 11, 16)),
                Content = tb
            };

            Window.Current.Content = sv;
        }

        private static void ConfigureDeviceChrome()
        {
            try
            {
                var view = ApplicationView.GetForCurrentView();
                if (PlatformHelper.IsXbox &&
                    ApiInformation.IsMethodPresent("Windows.UI.ViewManagement.ApplicationView", "SetDesiredBoundsMode"))
                {
                    SetXboxBoundsModeNoInline(view);
                }

                view.TitleBar.BackgroundColor = Color.FromArgb(255, 9, 11, 16);
                view.TitleBar.ForegroundColor = Colors.White;
                view.TitleBar.ButtonBackgroundColor = Color.FromArgb(255, 9, 11, 16);
                view.TitleBar.ButtonForegroundColor = Colors.White;
            }
            catch
            {
                // Ignore title bar styling errors.
            }

#if HAS_WINDOWS_MOBILE
            if (ApiInformation.IsTypePresent("Windows.UI.ViewManagement.StatusBar"))
            {
                try
                {
                    var statusBar = StatusBar.GetForCurrentView();
                    if (statusBar != null)
                    {
                        statusBar.BackgroundColor = Color.FromArgb(255, 9, 11, 16);
                        statusBar.BackgroundOpacity = 1.0;
                        statusBar.ForegroundColor = Color.FromArgb(255, 220, 230, 245);
                    }
                }
                catch
                {
                    // Ignore StatusBar configuration issues.
                }
            }
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SetXboxBoundsModeNoInline(ApplicationView view)
        {
            if (view != null)
            {
                view.SetDesiredBoundsMode(ApplicationViewBoundsMode.UseCoreWindow);
            }
        }

        private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            string msg = e != null && e.Exception != null
                ? e.Exception.ToString()
                : ("Failed to load Page " + (e != null && e.SourcePageType != null ? e.SourcePageType.FullName : "unknown"));
            if (e != null)
            {
                e.Handled = true;
            }
            AppLogger.Error("OnNavigationFailed: " + msg);
            SaveCrashLogAsync(msg);
            ShowStartupDiagnosticScreen(msg);
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                if (RecordingSessionManager.Instance.State == RecorderState.Recording)
                {
                    AppLogger.Info("Приложение свёрнуто, запись продолжается в независимом фоновом процессе.");
                }
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
