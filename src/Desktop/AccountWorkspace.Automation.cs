using System.Threading;
using System.Threading.Tasks;

namespace WindowsCalendar.Desktop;

internal sealed partial class AccountWorkspace
{
    // Use the editor sessions for single-record reads and copies. The session is
    // scoped to exactly the sources selected and authorized by the request.
    internal ReadService CreateService(UseSource use, AutomationRequests? requests = null)
    {
        async Task<T> Run<T>(AccessSource source, CancellationToken token,
            Func<EditorSession, CancellationToken, Task<T>> read) where T : class
        {
            T? result = null;
            await use(source, async (session, lifetime) =>
            {
                if (!session.Visible(source.Id)) throw new ChangeRejected("FORBIDDEN");
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
                stop.Token.ThrowIfCancellationRequested();
                result = await read(session, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
            });
            return result ?? throw new ChangeRejected("SOURCE_UNAVAILABLE");
        }

        return new ReadService(book, requests, Access)
        {
            Cloud = Reminders,
            ReadFile = (source, entry, file, token) => Run(source, token, (session, stop) =>
            {
                var change = session.Edit(entry.Id);
                if (change.ExpectedRevision != entry.Revision || change.Data.SourceId != source.Id)
                    throw new ChangeRejected("CONFLICT");
                return session.GetEventFileAsync(change.ItemId, entry.Revision, file, stop);
            }),
            ReadTaskNotes = (source, task, token) => Run(source, token, (session, stop) =>
            {
                if (!Access.Notes || session.LoadTaskNotes == null) throw new ChangeRejected("FORBIDDEN");
                var change = session.Edit(task.Id);
                if (change.ExpectedRevision != task.Revision || change.Data.SourceId != source.Id)
                    throw new ChangeRejected("CONFLICT");
                return session.LoadTaskNotes(change.ItemId, stop);
            }),
            DuplicateEvent = (source, entry, token) => Run(source, token, async (session, stop) =>
                await session.PrepareQuickAsync(new(entry.Id, Revision: entry.Revision, Command: ItemCommand.Duplicate), stop)
                    ?? throw new ChangeRejected("CONFLICT"))
        };
    }
}
