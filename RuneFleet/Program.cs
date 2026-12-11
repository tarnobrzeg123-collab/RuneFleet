using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Security.Principal;
using RuneFleet.Interop;
using RuneFleet.Services;

namespace RuneFleet
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (!ControlCommandLine.TryParse(args, out var request))
                return ShowError("Use --launch \"<name>\" or --launch-group \"<group>\".");

            // Keep the marker while the window is open, including when the pipe is disabled.
            using var instance = CreateInstanceMarker(out bool firstInstance, out var currentUser);
            if (request != null && (!firstInstance || (currentUser != null && HasOlderInstanceInThisSession(currentUser))))
                return Forward(request);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(request));
            return 0;
        }

        private static Mutex? CreateInstanceMarker(out bool firstInstance, out SecurityIdentifier? currentUser)
        {
            firstInstance = true;
            currentUser = null;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                currentUser = identity.User;
                if (currentUser != null)
                    return new Mutex(false, $@"Local\RuneFleet.App.{currentUser}", out firstInstance);
            }
            catch (UnauthorizedAccessException)
            {
                // A window running with elevated privileges may own the marker.
                firstInstance = false;
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or WaitHandleCannotBeOpenedException or SecurityException)
            {
                Trace.TraceWarning($"Could not create the RuneFleet instance marker ({ex.GetType().Name}).");
                firstInstance = true;
            }

            return null;
        }

        private static bool HasOlderInstanceInThisSession(SecurityIdentifier currentUser)
        {
            using var current = Process.GetCurrentProcess();
            var processes = Process.GetProcessesByName("RuneFleet");
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.Id != current.Id && process.SessionId == current.SessionId &&
                            process.MainWindowHandle != IntPtr.Zero && IsProcessOwnedBy(process.Id, currentUser))
                            return true;
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                        // A process may have exited or may be inaccessible.
                    }
                }
                return false;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        internal static bool IsProcessOwnedBy(int processId, SecurityIdentifier user)
        {
            using var process = NativeMethods.OpenProcess(ProcessAccessFlags.QueryLimitedInformation, false, processId);
            if (process.IsInvalid || !NativeMethods.OpenProcessToken(process, NativeMethods.TokenQuery, out var token))
                return false;

            using (token)
            {
                try
                {
                    using var identity = new WindowsIdentity(token.DangerousGetHandle());
                    return identity.User is { } owner && user.Equals(owner);
                }
                catch (Exception ex) when (ex is Win32Exception or SecurityException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        private static int Forward(ControlRequest request)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var response = ControlCommandLine.SendAsync(LocalControlPipe.Name, request, timeout.Token)
                    .GetAwaiter().GetResult();
                return response.Ok ? 0 : ShowError(response.Error ?? "RuneFleet rejected the command.");
            }
            catch (OperationCanceledException)
            {
                return ShowError("Timed out waiting for RuneFleet's local control API.");
            }
            catch (System.Text.Json.JsonException)
            {
                return ShowError("RuneFleet returned an invalid response.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ShowError("Communication with RuneFleet's local control API failed.");
            }
        }

        private static int ShowError(string message)
        {
            MessageBox.Show(message, "RuneFleet", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
