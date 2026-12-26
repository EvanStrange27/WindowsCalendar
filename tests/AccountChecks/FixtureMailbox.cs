namespace AccountChecks;

internal sealed class FixtureMailbox : ITaskMailbox
{
    public string Target { get; set; } = "fixture";
    internal bool LoseReply { get; init; }
    internal int Saves { get; private set; }
    internal TaskView? Item { get; set; }
    public int CountByMarker(string marker) => Item?.Title.Contains(marker) == true ? 1 : 0;
    public TaskView Read(string id) => Item?.Id == id ? Item : throw new GuardFailure("WrongId");
    public string Save(TaskView? baseline, string title, bool complete)
    {
        Guard.Require(baseline == Item, "Changed");
        Item = new TaskView(baseline?.Id ?? "fixture-task", title, complete, ++Saves);
        if (LoseReply) throw new TimeoutException();
        return Item.Id;
    }
}
