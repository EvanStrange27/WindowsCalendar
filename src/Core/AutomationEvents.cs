using System.Text.Json;
using static WindowsCalendar.Core.ToolInput;

namespace WindowsCalendar.Core;

public sealed partial class AutomationRequests
{
    public Func<string, string, bool>? CalendarMoveAllowed { get; init; }

    // Reusing a refused creation requires the same complete input, an untouched
    // recovery draft, and a fresh approval. Never expose draft fields to a caller.
    private ItemChange RetryCreation(ItemChange proposed, Guid requestId)
    {
        if (scope?.App is not { Desktop: true, Recovery: true } || !scope.CanWrite(proposed.Data.SourceId))
            throw new ChangeRejected("FORBIDDEN");
        if (!receipts.TryGetValue(requestId, out var receipt) || receipt.Value.Action != "event_create" ||
            receipt.Value.SourceId != proposed.Data.SourceId || !CanReadReceipt(receipt.Value))
            throw new ChangeRejected("NOT_FOUND");
        if (Queue.Find(requestId) is not { State: DispatchState.Failed, Change.ExpectedRevision: 0 } prior ||
            prior.Change.Data != proposed.Data || Queue.Item(prior.Change.ItemId) != null ||
            Queue.DraftRevision(prior.Change.ItemId) != 1 ||
            !Queue.Drafts.Any(d => d.ItemId == prior.Change.ItemId && d.RetryOf == requestId && d.Data == proposed.Data))
            throw new ChangeRejected("CONFLICT");
        return proposed with { ItemId = prior.Change.ItemId, RetryOf = requestId };
    }

    private ItemChange EventTarget(ItemChange item, string name, JsonElement args)
    {
        var selection = Text(args, "scope");
        if (demo != null)
        {
            if (selection != null && (selection != "series" || item.Data.Options?.Repeat == null))
                throw new ChangeRejected("INVALID_INPUT");
            return item;
        }
        var prior = Queue.Item(item.ItemId)!.Value.Link!.Base;
        bool repeatChange = args.TryGetProperty("patch", out var patch) && patch.TryGetProperty("repeat", out _);
        if (prior.Recurring)
        {
            if (selection == "series")
            {
                if (prior.SeriesMaster is not { } master || name == "event_move" && !prior.CanMoveSeries)
                    throw new ChangeRejected("READ_ONLY");
                return item with { Baseline = master, Data = master, WholeSeries = true };
            }
            if (selection != "occurrence" || name == "event_move" || repeatChange)
                throw new ChangeRejected("INVALID_INPUT");
        }
        else
        {
            if (selection == "series" && repeatChange && Text(patch, "repeat") != null)
            {
                if (string.IsNullOrEmpty(prior.UniqueId)) throw new ChangeRejected("READ_ONLY");
                return item with { WholeSeries = true };
            }
            if (selection != null || repeatChange) throw new ChangeRejected("INVALID_INPUT");
        }
        return item;
    }

    private ItemChange NormalizeEvent(ItemChange change, string[] fields)
    {
        var data = change.Data;
        if (scope != null)
        {
            if (fields.Contains("attachments") && !scope.Attachments || fields.Contains("notes") && !scope.Notes ||
                fields.Contains("location") && !scope.Locations || fields.Contains("url") && !scope.CalendarLinks)
                throw new ChangeRejected("FORBIDDEN");
            if (fields.Contains("notes") && data.Notes is { } notes)
            {
                if (notes.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                    throw new ChangeRejected("INVALID_INPUT");
                data = data with { Notes = notes.ReplaceLineEndings("\n") };
            }
        }
        var span = data.When!;
        data.Validate();
        if (!span.AllDay)
        {
            if (span.Start.Ticks % TimeSpan.TicksPerSecond != 0 || span.End.Ticks % TimeSpan.TicksPerSecond != 0)
                throw new ChangeRejected("INVALID_INPUT");
            if (scope != null)
            {
                // Calendar resources retain the original wall zone. New recurring
                // resources use the requested zone so that DST does not move them.
                string zone = change.Baseline?.When is { AllDay: false } prior ? prior.Zone :
                    data.Options?.Repeat != null ? span.Zone : "UTC";
                var original = TimeZoneInfo.FindSystemTimeZoneById(zone);
                span = new EventSpan(TimeZoneInfo.ConvertTime(span.Start, original),
                    TimeZoneInfo.ConvertTime(span.End, original), zone);
                data = data with { When = span };
            }
        }
        if (change.WholeSeries && data.Options?.Repeat == null) throw new ChangeRejected("INVALID_INPUT");
        if (data.Options?.Repeat is { } rule && (change.ExpectedRevision == 0 || change.WholeSeries || demo != null) &&
            change.MoveTo == null && !change.Delete &&
            !RecurrenceRule.StartsOn(rule, span.Start.DateTime, span.AllDay, TimeZoneInfo.FindSystemTimeZoneById(span.Zone)))
            throw new ChangeRejected("INVALID_INPUT");
        if (data == change.Baseline && change.MoveTo == null && !change.Delete) throw new ChangeRejected("CONFLICT");
        return change with { Data = data };
    }

    internal object Duplicate(Appointment entry, ItemChange? prepared)
    {
        Expire();
        if (!WriteEnabled) throw new ChangeRejected("READ_ONLY");
        if (previews.Count >= 64) throw new ChangeRejected("BUSY");
        var original = Edit(entry.Id);
        if (original.Data.When == null || original.ExpectedRevision != entry.Revision ||
            original.Data.SourceId != entry.SourceId) throw new ChangeRejected("CONFLICT");
        var data = original.Data;
        if (data.Options is { } options) data = data with { Options = (options with { Repeat = null }).Compact() };
        var copy = prepared ?? (demo != null ? new ItemChange(Guid.Empty, Guid.NewGuid(), 0, data)
            : throw new ChangeRejected("FORBIDDEN"));
        if (copy.ExpectedRevision != 0 || copy.Data.SourceId != data.SourceId || copy.ItemId == original.ItemId ||
            copy.MoveTo != null || copy.Delete || copy.WholeSeries || copy.Baseline != null || copy.Data.When == null ||
            copy.Data.Options?.Repeat != null) throw new ChangeRejected("CONFLICT");
        var target = demo != null ? DemoWorkspace.SourceName(data.SourceId) : VerifyScope(copy).DisplayName;
        string[] fields = copy.Data.Files.Count > 0 ? ["duplicate", "attachments"] : ["duplicate"];
        copy = NormalizeEvent(copy, fields);
        return Preview("event_duplicate", target, copy, fields, copyFrom: original);
    }

    private string Destination(ItemChange change)
    {
        string next = change.MoveTo!;
        if (next == change.Data.SourceId) throw new ChangeRejected("TARGET_REQUIRED");
        if (demo != null) return DemoWorkspace.SourceName(ResolveSource(next, true));
        var from = scope!.Granted.SingleOrDefault(s => s.Id == change.Data.SourceId);
        var target = scope.Granted.SingleOrDefault(s => s.Id == next);
        if (from == null || target == null || target.Kind != from.Kind || !scope.CanWrite(target.Id))
            throw new ChangeRejected("TARGET_REQUIRED");
        if (!scope.CanDelete(from.Id)) throw new ChangeRejected("FORBIDDEN");
        if (from.Kind == SourceKind.ICloud && CalendarMoveAllowed?.Invoke(from.Id, target.Id) != true)
            throw new ChangeRejected("TARGET_REQUIRED");
        if (target.AccountId != from.AccountId && (from.Kind == SourceKind.Outlook ||
            change.Data.Files.Any(f => f.Kind == EventFileKind.Managed))) throw new ChangeRejected("TARGET_REQUIRED");
        return target.DisplayName;
    }
}
