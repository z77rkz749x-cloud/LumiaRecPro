using System;
using LumiaRecPro.Models;
using LumiaRecPro.Services;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation.Metadata;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace LumiaRecPro
{
    public sealed partial class App : Application
    {
        public static string PendingToastArgument { get; set; }

        public App()
        {
            this.InitializeComponent();
            this.Suspending += OnSuspending;
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            EnsureRootFrameAndShow(e.Arguments);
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
                ConfigureMobileChrome();
            }

            if (!string.IsNullOrEmpty(activationArg))
            {
                PendingToastArgument = activationArg;
            }

            if (rootFrame.Content == null)
            {
                rootFrame.Navigate(typeof(MainPage), activationArg);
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

        private static void ConfigureMobileChrome()
        {
            try
            {
                ApplicationView.GetForCurrentView().TitleBar.BackgroundColor = Color.FromArgb(255, 9, 11, 16);
                ApplicationView.GetForCurrentView().TitleBar.ForegroundColor = Colors.White;
                ApplicationView.GetForCurrentView().TitleBar.ButtonBackgroundColor = Color.FromArgb(255, 9, 11, 16);
                ApplicationView.GetForCurrentView().TitleBar.ButtonForegroundColor = Colors.White;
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
                    statusBar.BackgroundColor = Color.FromArgb(255, 9, 11, 16);
                    statusBar.BackgroundOpacity = 1.0;
                    statusBar.ForegroundColor = Color.FromArgb(255, 220, 230, 245);
                }
                catch
                {
                    // Ignore StatusBar configuration issues.
                }
            }
#endif
        }

        private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        private void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                if (RecordingSessionManager.Instance.State == RecorderState.Recording)
                {
                    AppLogger.Info("Приложение свёрнуто, активна запись через внешний процесс CMD Injector.");
                }
            }
            finally
            {
                deferral.Complete();
            }
        }
    }
}
