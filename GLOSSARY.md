# Porchlight

Porchlight is a Windows desktop client for persistent terminal workspaces, currently backed by `herdr-core` (`hc`).

These terms separate what keeps running on a machine from how a viewer organizes, connects, and draws it.

## Language

**Machine**:
A computer where a space lives or a terminal session runs. A terminal session’s execution machine can differ from its space’s owning machine.
_Avoid_: Server, host

**Space**:
A project-sized group of related tabs owned by one machine.
_Avoid_: Session, workspace

**Tab**:
A page in a space that owns a tiled layout of one or more panes.
_Avoid_: Window, terminal, session

**Split**:
A binary layout node inside a tab that divides space between two child nodes along a direction and ratio.
_Avoid_: Row, column, container

**Pane**:
A leaf position in a tab’s tiled layout occupied by one terminal session.
_Avoid_: Terminal, session, block, view

**Terminal session**:
A running program and its persistent terminal state on its execution machine. It exists whether zero, one, or several viewers are attached, and whether or not it occupies a pane.
_Avoid_: Tab, pane, surface, terminal block

**Backstage**:
Live terminal sessions running outside any tiled pane—and the overlay picker and card that view them (retaining final output on exit)—with optional parent/child lineage.
_Avoid_: Unassigned, temporary tabs, sub-agent rows

**Viewer**:
A client application connected to a workspace backend.
_Avoid_: Client, attachment

**Attachment**:
A viewer’s temporary stream connection to a terminal session. An attachment can stay open while its terminal view is hidden; ending it does not end the session.
_Avoid_: Session

**Terminal surface**:
A UI-framework-independent terminal instance with its own local screen, viewport, and selection. It operates on a byte stream from an attachment, a local shell, or read-only sample data.
_Avoid_: Session, terminal control, view

**Terminal view**:
The UI-framework control that hosts a terminal surface inside a window or pane.
_Avoid_: Surface, session
