using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

internal sealed partial class ReminderManager : ICloudAutomation
{
    IEnumerable<Todo> ICloudAutomation.AutomationTasks() => AutomationTasks();
    bool ICloudAutomation.CanAutomate(Todo task) => CanAutomate(task);
    CloudMutation ICloudAutomation.PrepareReminder(AccessSource source, string name, JsonElement args,
        AutomationFiles? files) => PrepareReminder(source, name, args, files);
    Task<object> ICloudAutomation.NotesAsync(AccessSource source, string name, JsonElement args,
        bool canWrite, CancellationToken token, AutomationFiles? files) =>
        new NotesAutomation(this).ExecuteAsync(source, name, args, canWrite, token, files);
}
