global using System.IO;
global using System.Net.Http;

namespace AccountChecks;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0) return Offline.Run();
        if (args is ["--icloud"])
        {
            try
            {
                using var file = Receipt<EventRecord>.Local("icloud");
                return new System.Windows.Application().Run(new CloudWindow(file));
            }
            catch (Exception ex) { Console.WriteLine($"Stopped={ex.GetType().Name}"); return 1; }
        }
        if (args is ["--outlook", "prepare"] or ["--outlook", "create" or "rename" or "complete" or "reopen" or "inspect", _])
        {
            try
            {
                using var file = Receipt<TaskRecord>.Local("outlook");
                var check = new TaskCheck(file, new ClassicMailbox());
                var status = check.Run(args[1], args.ElementAtOrDefault(2));
                Console.WriteLine($"UniqueDefault=True Check={status.Code} Stage={status.Stage}");
                if (args[1] != "prepare")
                    Console.WriteLine($"SameItem=True Unique=True Renamed={status.Renamed} Completed={status.Completed} ExternalChange={status.Changed}");
                return 0;
            }
            catch (GuardFailure refused) { Console.WriteLine($"Stopped={refused.Message}"); }
            catch (Exception ex) { Console.WriteLine($"Stopped={ex.GetType().Name} Status={ex.HResult:X8}"); }
            return 1;
        }
        return 2;
    }
}
