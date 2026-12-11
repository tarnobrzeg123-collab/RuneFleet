using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace RuneFleet.Services
{
    internal static class ControlCommandLine
    {
        private const int MaxResponseBytes = 1024 * 1024;
        private const string Unavailable = "RuneFleet is not running or local control is not enabled. Check Settings in RuneFleet.";
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal static bool TryParse(string[] args, out ControlRequest? request)
        {
            request = null;
            if (args.Length == 0)
                return true;
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
                return false;

            request = args[0] switch
            {
                "--launch" => new("launch", Name: args[1]),
                "--launch-group" => new("launchGroup", Group: args[1]),
                _ => null
            };
            return request != null;
        }

        internal static async Task<ControlResponse> SendAsync(string name, ControlRequest request,
            CancellationToken token)
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try
            {
                await client.ConnectAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return ControlResponse.Fail(Unavailable);
            }
            catch (UnauthorizedAccessException)
            {
                return ControlResponse.Fail("Access to the RuneFleet control pipe was denied. Its owner could not be verified.");
            }

            // CurrentUserOnly compares against the token's default owner, which can differ from its user SID.
            using var identity = WindowsIdentity.GetCurrent();
            try
            {
                var owner = client.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
                if (identity.User == null || !identity.User.Equals(owner))
                    return ControlResponse.Fail("RuneFleet control pipe owner mismatch. Expected the current Windows user.");
            }
            catch (UnauthorizedAccessException)
            {
                return ControlResponse.Fail("The RuneFleet control pipe owner could not be verified.");
            }

            var line = JsonSerializer.Serialize(request, LocalControlApi.JsonOptions) + "\n";
            await client.WriteAsync(Utf8.GetBytes(line), token).ConfigureAwait(false);
            return await ReadResponseAsync(client, token).ConfigureAwait(false);
        }

        private static async Task<ControlResponse> ReadResponseAsync(Stream client, CancellationToken token)
        {
            using var reply = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = await client.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
                int length = newline < 0 ? read : newline;
                if (reply.Length + length > MaxResponseBytes)
                    return ControlResponse.Fail("RuneFleet's response exceeded 1 MiB.");

                reply.Write(buffer, 0, length);
                if (newline >= 0)
                    return JsonSerializer.Deserialize<ControlResponse>(
                        reply.GetBuffer().AsSpan(0, (int)reply.Length), LocalControlApi.JsonOptions)
                        ?? ControlResponse.Fail("RuneFleet returned an invalid response.");
            }

            return ControlResponse.Fail("RuneFleet disconnected before replying.");
        }
    }
}
