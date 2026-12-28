using System.Collections.Immutable;
using Porchlight.Multiplexer;

namespace Porchlight.App;

internal sealed partial class ScriptedMultiplexer
{
    static readonly MachineId Zephyr = new("z:9"), Alpine = new("a:1"), Mesa = new("k:0");
    static readonly SpaceId Work = new("z:work"), Lab = new("a:lab");
    static readonly TabId Zulu = new("z@nine"), Atlas = new("a@two");
    static readonly TerminalSessionId Olive = new("olive:7"), Amber = new("amber:4");

    static readonly SpaceId Garden = new("b:garden");
    static readonly TabId NewTab = new("b@new"), First = new("s@first");
    static readonly TerminalSessionId Iris = new("iris:2"), Fern = new("fern:3");

    static readonly TerminalSessionId West = new("west:5"), East = new("east:9"), Zinc = new("zinc:6"), Argon = new("argon:8");

    static readonly ProgramIdentity Pi = new("Pi", "pi");

    ProgramIdentity? oliveProgram;
    ImmutableArray<SpaceSnapshot> alpineSpaces = [];
    SpaceSnapshot work = new(Work, Zephyr, "Work", [
        new(Zulu, Work, "Zulu", "Zulu", new PaneNode(Olive)),
        new(Atlas, Work, "Atlas", "Atlas", new PaneNode(Amber))]);
    SpaceSnapshot lab = new(Lab, Zephyr, "Lab", [new(new("p@pair"), Lab, "Pair", "Pair",
        new SplitNode(SplitDirection.Horizontal, 0.4, new PaneNode(West), new PaneNode(East)))]);
    ImmutableArray<(TerminalSessionSnapshot Session, SpaceId? Origin)> backstage = [
        (new(Zinc, Alpine, "Zinc", new("Zinc editor", "claude-code")), null), (new(Argon, Alpine, "Argon"), null),
        (new(new("ruby:5"), Alpine, "Ruby"), Work), (new(new("jade:3"), Alpine, "Jade"), Work)];
    ImmutableArray<AgentSnapshot> agents = [new(East, new("pi", "pi"), AgentStatus.Working)];

    LaunchTarget? BindLaunch(MachineSnapshot[] machines, TerminalSessionSnapshot[] sessions)
    {
        if (requestedMachine == null && requestedSession == null) return null;
        var session = sessions.FirstOrDefault(s => s.Id.Value == requestedSession);
        // An unqualified miss belongs to the default machine, not an unknown machine.
        var machine = requestedMachine == null
            ? session?.ExecutionMachineId ?? machines[0].Id
            : machines.FirstOrDefault(m => m.DisplayName == requestedMachine)?.Id;
        return new(machine, session?.ExecutionMachineId == machine ? session?.Id : null, Exact: requestedSession != null);
    }

    void Catalog(MultiplexerCapabilities? capabilities = null, bool localAlpine = false)
    {
        MachineSnapshot[] machines = [
            new(Zephyr, "Zephyr", false, MachineState.Connected, "Ready", null, [work, lab]),
            new(Alpine, "Alpine", localAlpine, MachineState.Connected, "Ready", null, alpineSpaces),
            new(Mesa, "Mesa", false, MachineState.Unavailable, "Behind schedule", "Wait for Mesa.", [])
        ];
        var placedSessions = from machine in machines
                             from space in machine.Spaces
                             from tab in space.Tabs
                             from id in tab.Layout.Panes()
                             select new TerminalSessionSnapshot(id, machine.Id, $"private-{tab.Title}",
                                 Program: id == West ? new("Claude Code", "claude-code") : id == Olive ? oliveProgram : null,
                                 DisplayLocator: id == Olive ? "Zephyr/t91" : null);
        var sessions = placedSessions.Concat(backstage.Select(b => b.Session)).ToArray();
        var previous = CurrentSnapshot;
        var launch = previous.Connection == ConnectionState.Connecting ? BindLaunch(machines, sessions) : previous.Launch;
        Publish(previous.Next(capabilities ?? previous.Capabilities, machines, sessions,
            backstage.Select(b => new BackstageEntry(b.Session.Id, Zephyr, b.Origin)), agents, "Test catalog warning.", launch));
    }

    void Raise(TerminalSessionId id)
    {
        var pane = CurrentSnapshot.FindPlacement(id)!;
        Require(watched != id, "Unexpected watched pane");
        agents = [new(id, Pi, AgentStatus.NeedsInput)];
        EnqueueAttention(new(id, AttentionKind.NeedsInput, null, Pi,
            pane.Machine.DisplayName, pane.Space.DisplayName, pane.Session.Title));
        Catalog();
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    IEnumerable<(string Name, Action Apply)> Scenario(string firstStep)
    {
        void Launch()
        {
            SettingsGate.SetResult();
            Catalog(new(true, true, true), localAlpine: firstStep == "local-icons");
        }

        if (firstStep is "launch" or "launch-unattached" or "local-icons")
        {
            yield return (firstStep, Launch);
            if (firstStep == "launch-unattached")
                yield return ("unattached", () => Require(attachCalls == 0, "Unexpected startup attachment"));
            if (firstStep == "local-icons")
                yield return ("detect-laptop", () => { });
            yield break;
        }

        if (firstStep == "live-card")
        {
            yield return (firstStep, Launch);
            yield return ("lose-card", () => attachments[Argon].LoseStream("Card stream interrupted."));
            yield break;
        }

        if (firstStep is "family" or "pointer-family")
        {
            var ids = Enumerable.Range(0, 33).Select(i => new TerminalSessionId($"seed:{90 - i}")).ToArray();
            void Family(string last, bool grouped = true)
            {
                var live = CurrentSnapshot;
                var sessions = ids.Select((id, i) => new TerminalSessionSnapshot(id, i == 1 ? Alpine : Zephyr,
                    i switch { 0 => "Foundation", 1 or 2 => "Compile", 32 => last, _ => $"Task {i}" },
                    Folder: i switch
                    {
                        1 or 2 => $"/projects/a-very-long-folder/hidden-segment/and-a-longer-folder/build-{i}/artifacts",
                        5 => "/home",
                        6 => "/projects/" + new string('w', 60) + "·real/" + new string('z', 60),
                        _ => null
                    },
                    DisplayLocator: i switch { 0 => null, 4 => "needle", 5 => new string('W', 80) + "needle", _ => $"ref {i}" }));
                TerminalSessionId? origin = grouped ? Olive : null;
                var family = ids.Select((id, i) => new BackstageEntry(id, Zephyr, Work, origin, i == 0 ? null : ids[i - 1]));
                // A sibling below the chain keeps a branch running through recycled rows.
                Publish(live.Next(default, live.Machines,
                    [.. live.Sessions.Values.Where(s => live.FindPlacement(s.Id) != null), .. sessions,
                     new(Argon, Zephyr, " ", DisplayLocator: "Sibling")],
                    [.. family.Reverse(), new(Argon, Zephyr, Work, origin, ids[0])], live.Agents));
            }
            yield return (firstStep, () => { Launch(); Family("Finish"); });
            if (firstStep == "pointer-family")
            {
                void Browsing() => Require(attachCalls == 0, "Browsing attached a terminal");
                yield return ("hover-last-result", Browsing); // Clipped row
                yield return ("hover-last-result", Browsing); // Same pixel after scrolling
                yield return ("hover-last-result", Browsing); // Filtered child
                yield return ("hover-last-result", Browsing); // Same pixel after Up
                yield return ("hover-search", Browsing);
                yield return ("hover-last-result", Browsing);
                yield return ("hover-search", Browsing);
                yield return ("picked-child", () => Require(attachCalls == 1 && attachments.ContainsKey(ids[5]), "Expected only the hovered child"));
                yield break;
            }
            yield return ("flat-family", () => Family("Finish", grouped: false));
            yield return ("grouped-family", () => Family("Finish"));
            yield return ("refresh-family", () => { Family("Updating"); Family("Complete"); });
            yield return ("still-browsing", () => Require(attachCalls == 0, "Browsing attached a terminal"));
            yield return ("picked-leaf", () => Require(attachCalls == 1 && attachments.ContainsKey(ids[^1]), "Expected only the last session"));
            yield break;
        }

        if (firstStep == "icon-references")
        {
            yield return (firstStep, () => { oliveProgram = new("Program", "program"); Launch(); });
            yield return ("agent-reference", () => { oliveProgram = new("Agent", "agent"); Catalog(); });
            yield return ("unknown-program", () => { oliveProgram = new("Custom", "unknown"); Catalog(); });
            yield return ("unknown-agent", () => { agents = [new(Olive, oliveProgram!, AgentStatus.Working)]; Catalog(); });
            yield break;
        }

        if (firstStep == "reject")
        {
            yield return ("reject", () =>
            {
                rejection = (Olive, new(AttachmentEndKind.Unavailable, "Pane access refused."));
                Launch();
            });
            yield return ("recovered", () => Require(
                attachments[Olive].Ready is { IsCompletedSuccessfully: true, Result: false } && watched == Amber,
                "Expected a pre-grant refusal and a watch on the live sibling"));
            yield break;
        }

        if (firstStep == "stream-loss")
        {
            yield return ("stream-loss", Launch);
            yield return ("lose-stream", () =>
            {
                Require(watched == Amber, "Expected the mounted Atlas pane");
                attachments[Amber].LoseStream("Pane stream interrupted.");
            });
            yield return ("remove-lost-tab", () =>
            {
                Require(CurrentSnapshot.Connection == ConnectionState.Connected && watched == null && !attachments[Olive].IsEnding,
                    "Stream loss should clear the watch but keep the catalog and warm pane");
                work = work with { Tabs = [work.Tabs[0]] };
                Catalog();
            });
            yield return ("warm-sibling", () => Require(watched == Olive && attachCalls == 2,
                "Expected the original warm pane on explicit selection"));
            yield break;
        }

        if (firstStep == "renewal")
        {
            yield return ("renewal", Launch);
            yield return ("before-drop", () => Raise(Olive));
            yield return ("drop-machine", () =>
            {
                Require(delivered.Contains(Olive) && !attachments[Amber].IsEnding, "Expected live attention and a mounted sibling");
                Retract(Olive);
                var live = CurrentSnapshot;
                var zephyr = live.FindMachine(Zephyr)!;
                var offline = zephyr with { State = MachineState.Unavailable, StatusLabel = "Reconnecting", Spaces = [] };
                Publish(live.Next(live.Capabilities, live.Machines.Replace(zephyr, offline), [], [], [],
                    live.DiagnosticWarning, live.Launch));
            });
            yield return ("reconnect", () =>
            {
                Require(watched == null && delivered.Count == 0 && outbox.Count == 0, "Expected drained retraction before reconnect");
                renewingSession = Amber;
                agents = [new(Olive, Pi, AgentStatus.Done)]; // Baseline only, no attention edge.
                Catalog();
            });
            yield return ("renewed", () => Require(renewingSession == null && watched == Amber && attachCalls == 2,
                "Expected a fresh attachment and watch on the selected Atlas pane"));
            yield break;
        }

        if (firstStep == "offline")
        {
            expectedCloses = 1;
            yield return ("offline", Launch);
            yield return ("refuse-elsewhere", () =>
            {
                Require(creating?.Machine == Alpine, "Expected creation on Alpine");
                CompleteCreation(new CreateResult.Failed("Alpine is full."));
            });
            yield return ("refuse-mesa", () => CompleteReconnect(Mesa, new ReconnectResult.Failed("Mesa cannot retry yet.")));
            yield return ("alert", () => Raise(Amber));
            yield return ("disconnect", () =>
            {
                Require(creating?.Space == Work && closing?.Tab == Atlas && reconnecting.ContainsKey(Mesa),
                    "Expected creation, close and Mesa reconnect in flight");
                Require(watched == null && delivered.Contains(Amber), "Expected an alert over the covered pane");
                Disconnect();
            });
            yield break;
        }

        expectedCloses = 2;
        yield return ("catalog", () => Catalog(new(true, true, false)));
        yield return ("settings", () =>
        {
            Require(launchDisplay == null && attachCalls == 0, "Published colors or attached before settings resolved");
            SettingsGate.SetResult();
        });
        yield return ("warm", () =>
        {
            var attachment = attachments[Olive];
            Require(!attachment.IsEnding && attachment.Inputs == 1 && attachment.Replies == 1,
                "Expected one input and one automatic reply on the original attachment");
            Require(!attachment.Sizes.IsEmpty, "Missing resize");
            Require(attachment.FocusChanges.SkipWhile(f => !f).Contains(false), "Missing focus transition");
            Catalog(new(false, false, false));
        });
        yield return ("accept-mesa", () => CompleteReconnect(Mesa, new ReconnectResult.Accepted()));
        yield return ("tab-only", () => Catalog(new(false, true, false)));
        yield return ("refuse-tab", () =>
        {
            Require(creating?.Space == Work, "Expected a tab in Work");
            CompleteCreation(new CreateResult.Failed("No capacity."));
        });
        yield return ("space-close", () => Catalog(new(true, false, true)));
        yield return ("refuse-space", () =>
        {
            Require(creating?.Machine == Zephyr, "Expected a space on Zephyr");
            CompleteCreation(new CreateResult.Failed("Space quota reached."));
        });
        yield return ("refuse-close", () => CompleteClose(Atlas, new CloseResult.Failed("Still busy.")));
        yield return ("full", () => Catalog(new(true, true, true)));
        yield return ("place-tab", () =>
        {
            Require(creating?.Space == Work && !attachments[Olive].IsEnding, "Expected a tab in Work with the active attachment intact");
            work = work with { Tabs = work.Tabs.Add(new(NewTab, Work, "Iris", "Iris", new PaneNode(Iris))) };
            Catalog();
        });
        yield return ("confirm-tab", () => CompleteCreation(new CreateResult.Created(Work, NewTab)));
        yield return ("remove-tab", () =>
        {
            Require(closing?.Tab == NewTab, "Missing selected tab close");
            work = work with { Tabs = work.Tabs.RemoveAt(2) };
            Catalog();
        });
        yield return ("accept-close", () => CompleteClose(NewTab, new CloseResult.Accepted()));
        yield return ("create-space", () =>
        {
            Require(creating?.Machine == Alpine, "Expected a space on Alpine");
            alpineSpaces = [new(Garden, Alpine, "Garden", [new(First, Garden, "Fern", "Fern", new PaneNode(Fern))])];
            // Unlike the split tab checkpoints, return the reply in the same turn
            // as placement, without waiting for the window to repaint.
            Catalog();
            CompleteCreation(new CreateResult.Created(Garden, First));
        });
        var mocha = new TerminalDisplay(new(205, 214, 244), new(30, 30, 46), new(245, 224, 220));
        var latte = new TerminalDisplay(new(76, 79, 105), new(239, 241, 245), new(220, 138, 120));
        TerminalSessionId[] views = [Olive, Amber, Zinc]; // hidden, covered and Backstage
        Dictionary<TerminalSessionId, int> sizes = [];
        yield return ("dark", () =>
        {
            Require(launchDisplay == mocha, "Missing default launch colors");
            foreach (var id in views)
            {
                var view = attachments[id];
                Require(view.HasDisplay(0, mocha with { Cell = attachments[Olive].InitialDisplay!.Cell }),
                    $"Wrong initial display on {id}");
                sizes[id] = view.Sizes.Count;
            }
        });
        void CheckColors(TerminalDisplay expected, int updates)
        {
            Require(launchDisplay == expected, "Launch colors did not follow the theme");
            foreach (var id in views)
            {
                var view = attachments[id];
                Require(view.HasDisplay(updates, expected with { Cell = view.InitialDisplay!.Cell }),
                    $"Wrong live display on {id}");
                Require(view.Sizes.Count == sizes[id], $"Color change resized {id}");
            }
        }
        yield return ("light", () => CheckColors(latte, 1));
        TerminalDisplay system = latte;
        int updates = 1;
        yield return ("system", () =>
        {
            if (launchDisplay == mocha) { system = mocha; updates++; }
            CheckColors(system, updates);
        });
        for (int i = 0; i < 2; i++)
        {
            yield return ("toggle-system-theme", () =>
            {
                system = system == latte ? mocha : latte;
                CheckColors(system, ++updates);
            });
        }
        yield return ("font", () =>
        {
            var cell = attachments[Zinc].Updates.Last().Cell;
            Require(launchDisplay == system && cell?.Height > attachments[Zinc].InitialDisplay!.Cell!.Height,
                "Expected larger Backstage cells without changing launch defaults");
            foreach (var id in views)
            {
                var view = attachments[id];
                Require(view.HasDisplay(updates + 1, system with { Cell = cell }),
                    $"Expected one complete font update on {id}");
            }
            Require(attachments[Olive].Sizes.Count == sizes[Olive], "Font change resized a hidden pane");
        });
        yield return ("exit-card", () =>
        {
            Require(attachments[Amber].Inputs == 0 && attachments[Zinc].Inputs == 1, "Input escaped the card");
            backstage = backstage.RemoveAt(0);
            Catalog();
            attachments[Zinc].Exit("Zinc finished.");
        });
        yield return ("remove-sibling", () =>
        {
            lab = lab with { Tabs = [lab.Tabs[0] with { Layout = new PaneNode(West) }] };
            agents = [];
            Catalog();
        });
        yield return ("remove-last", () =>
        {
            lab = lab with { Tabs = [] };
            Catalog();
            attachments[West].Exit("West finished.");
        });
        yield return ("foreground", () => Raise(Olive));
        yield return ("watched", () =>
        {
            Require(watched == Olive && !delivered.Contains(Olive) && outbox.Count == 0,
                "Expected the exact watch and a drained retraction");
            agents = [new(Olive, Pi, AgentStatus.Idle)];
            Catalog();
        });
        yield return ("background", () => Raise(Amber));
        yield return ("vanish", () =>
        {
            Retract(Amber);
            agents = [];
            work = work with { Tabs = [work.Tabs[0]] };
            Catalog();
        });
    }
}
