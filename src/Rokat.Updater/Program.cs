using Rokat.Contracts.Updates;
using Rokat.PortableUpdate;

namespace Rokat.Updater;

/// <summary>Command-line entry point for the portable update helper.</summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        var stage = args.Length > 0 && args[0] == "stage";
        try
        {
            if (args is ["--release-key-ids"])
            {
                foreach (var id in PortableUpdateEnvironment.GetReleaseKeyIds(typeof(Program).Assembly)) Console.WriteLine(id);
                return 0;
            }
            if (args.Length < 3) throw new ArgumentException("Expected a command and --root.");
            var command = args[0];
            var separator = Array.IndexOf(args, "--");
            var options = separator < 0 ? args[1..] : args[1..separator];
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var retry = false;
            for (var index = 0; index < options.Length; index++)
            {
                var name = options[index];
                if (name == "--retry" && command == "stage" && !retry) { retry = true; continue; }
                if (name is not ("--root" or "--package" or "--manifest" or "--wait-pid" or "--data-directory" or "--previous") ||
                    ++index >= options.Length || !values.TryAdd(name, options[index]))
                    throw new ArgumentException("Invalid update arguments.");
            }
            if (!values.TryGetValue("--root", out var root)) throw new ArgumentException("Missing --root.");
            root = Path.GetFullPath(root);
            var keys = ReleaseManifestVerifier.EmbeddedKeys(typeof(Program).Assembly);
            switch (command)
            {
                case "supervise" when values.Count == 1 && separator >= 0:
                    var message = PortableLauncher.Supervise(root, args[(separator + 1)..], keys);
                    if (message is null) return 0;
                    Console.Error.WriteLine(message);
                    return 1;
                case "stage" when values.Count == (values.ContainsKey("--data-directory") ? 4 : 3) && separator < 0 &&
                                      values.TryGetValue("--package", out var package) &&
                                      values.TryGetValue("--manifest", out var manifest):
                    PortableUpdater.Stage(root, Path.GetFullPath(package), Path.GetFullPath(manifest), keys, retry,
                        values.GetValueOrDefault("--data-directory"));
                    return 0;
                case "apply" when values.Count == 2 && values.TryGetValue("--wait-pid", out var pid) &&
                                      int.TryParse(pid, out var processId):
                    PortableUpdater.Apply(root, processId, separator < 0 ? [] : args[(separator + 1)..], keys);
                    return 0;
                case "restore" when values.Count == 3 && values.TryGetValue("--wait-pid", out var waitPid) &&
                                         int.TryParse(waitPid, out var desktopId) && values.TryGetValue("--previous", out var previous):
                    PortableUpdater.Restore(root, desktopId, previous, separator < 0 ? [] : args[(separator + 1)..]);
                    return 0;
                default:
                    throw new ArgumentException("Unknown command or invalid arguments.");
            }
        }
        catch (PortableUpdateBusyException error) { Console.Error.WriteLine(error.Message); return 2; }
        catch (PortableUpdateRetryRequiredException error) { Console.Error.WriteLine(error.Message); return 3; }
        catch (UnauthorizedAccessException error) when (stage) { Console.Error.WriteLine(error.Message); return 4; }
        catch (PortableUpdateDiskFullException error) when (stage) { Console.Error.WriteLine(error.Message); return 5; }
        catch (IOException error) when (stage && (error.HResult & 0xffff) is 39 or 112)
        { Console.Error.WriteLine(error.Message); return 5; }
        catch (Exception error) when (stage && error is InvalidDataException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        { Console.Error.WriteLine(error.Message); return 6; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
