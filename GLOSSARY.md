# Porchlight

Porchlight is a Windows desktop client for persistent HerdR terminals. These terms separate what keeps running on a machine from how a viewer organizes, connects, and draws it.

## Language

**Terminal session**:
A running program and its persistent terminal state on the owning machine. It exists whether zero, one, or several viewers are attached.
_Avoid_: Tab, pane, surface

**Root**:
A terminal session with no parent. A Root can occupy a workspace tab; its descendants appear in Backstage.
_Avoid_: Tab, parent terminal

**Attachment**:
A viewer’s temporary byte-stream connection to a terminal session. An attachment can stay open while its terminal view is hidden. Ending it does not end the session.
_Avoid_: Session

**Terminal surface**:
A UI-framework-independent interactive terminal instance with its own local screen, viewport, and selection. It operates on a byte stream from an attachment, a local shell, or sample data.
_Avoid_: Session, terminal control, view

**Terminal view**:
The UI-framework control that hosts a terminal surface inside a window or pane.
_Avoid_: Surface, session

**Backstage**:
The unsupervised pickers and overlay card for live descendant terminal sessions spawned from Porchlight’s root workspace terminals, outside the tab strip and agent roster.
_Avoid_: Unassigned, temporary tabs, sub-agent rows
