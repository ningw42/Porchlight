# Terminal view

- Keep workers on the binding and controller, never a XAML object. Reserve the stream through reply delivery, but call the sink outside native calls and the controller gate.
- A view accepts one byte source. Detachment stops delivery without ending a session. Hidden and covered views still parse VT and send protocol replies.
- Keep specimens and diagnostics in the Playground. The [managed tests](../../tests/TESTING.md#terminal-foundation) run the controller without a XAML window.
