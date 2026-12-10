using System;
using System.Collections.Generic;
using System.Linq;

namespace SchoolMessenger.Contracts;

public record RosterFolder(string Id, string? ParentId, string Name, string[] MemberIds);
// Ordered: an administrator has set the order of the folders and of the people in each; otherwise both read 가나다 order.
// Display: what the 조직도 shows beside each name, set by an administrator for the whole school. An older program sends none,
// which leaves the school's choice as it was; an older server sends none, which reads as both shown.
public record RosterFolders(int Revision, RosterFolder[] Folders, bool Ordered = false, RosterDisplay? Display = null);

public record RosterDisplay(bool Position = true, bool Department = true)
{
    public static readonly RosterDisplay Both = new();
    // The faint words after a name: 직책 · 부서, leaving out what the school hides and a 부서 that repeats the 직책.
    public string Role(string position, string department) =>
        string.Join(" · ", new[] { Position ? position : "", Department ? department : "" }.Where(t => t.Length > 0).Distinct());
}

public record RosterGroup(string Key, string Name, string[] DirectIds, RosterGroup[] Children)
{
    public string[] AllIds() => DirectIds.Concat(Children.SelectMany(child => child.DirectIds)).Distinct().ToArray();

    public static RosterGroup[] Build(RosterFolder[]? folders, (string Id, string Label, string Department)[] people,
        string query, bool hideEmpty = false, bool ordered = false)
    {
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (folders is null)
            return people.GroupBy(person => person.Department).OrderBy(group => group.Key)
                .Select(group => new RosterGroup("department:" + group.Key, group.Key,
                    group.Where(person => Matches(person.Label) || Matches(group.Key)).Select(person => person.Id).ToArray(), []))
                .Where(group => group.DirectIds.Length > 0).ToArray();

        var labels = people.ToDictionary(person => person.Id, person => person.Label);
        var assigned = folders.SelectMany(folder => folder.MemberIds).ToHashSet();
        var children = folders.ToLookup(folder => folder.ParentId);
        RosterGroup Project(RosterFolder folder, bool ancestorMatches, bool root)
        {
            var matches = ancestorMatches || Matches(folder.Name);
            return new("folder:" + folder.Id, folder.Name,
                folder.MemberIds.Where(id => labels.TryGetValue(id, out var label) && (matches || Matches(label))).ToArray(),
                root ? Arrange(children[folder.Id]).Select(child => Project(child, matches, false))
                    .Where(Visible).ToArray() : []);
        }
        bool Visible(RosterGroup group) => group.DirectIds.Length > 0 || group.Children.Length > 0 ||
            !hideEmpty && query.Length == 0;
        IEnumerable<RosterFolder> Arrange(IEnumerable<RosterFolder> list) => ordered ? list : list.OrderBy(folder => folder.Name);
        var groups = Arrange(children[null]).Select(folder => Project(folder, false, true))
            .Where(Visible).ToList();
        var unassigned = people.Where(person => !assigned.Contains(person.Id) &&
            (Matches(person.Label) || Matches("미분류"))).Select(person => person.Id).ToArray();
        if (unassigned.Length > 0) groups.Add(new("unclassified", "미분류", unassigned, []));
        return groups.ToArray();
    }
}
