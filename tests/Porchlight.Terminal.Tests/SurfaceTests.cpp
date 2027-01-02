#define NOMINMAX
#include <objbase.h>
#include "Test.h"
#include <optional>
#include <thread>

void renderTests();
std::string_view kittyGraysSnapshot();

static pt_frame draw(pt_target* target, pt_surface* s, uint32_t flags, uint32_t expected)
{
    pt_frame frame;
    assert(pt_target_draw(target, s, flags, &frame) == PT_OK);
    assert(!frame.bind_swap_chain && frame.outcome == expected);
    return frame;
}

static void lifecycle()
{
    assert(pt_abi_version() == 8);
    pt_surface* surface = nullptr;
    assert(pt_surface_create(nullptr, &surface) == PT_OK);
    pt_state state{};
    assert(pt_surface_get_state(surface, &state) == PT_OK);
    assert(state.phase == PT_PHASE_UNOPENED && state.mapping_epoch == 1 && !state.has_selection);
    pt_changed_flags flags;
    assert(write(surface, "early") == PT_INVALID_STATE);
    assert(pt_surface_commit_initial_vt(surface, &flags) == PT_INVALID_STATE);
    assert(pt_surface_begin(surface, 3, &flags) == PT_INVALID_ARG);
    pt_target* target;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_surface_end(surface, PT_END_EOF, nullptr) == PT_INVALID_STATE);
    draw(target, surface, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_WAITING);
    assert(pt_surface_begin(surface, PT_SOURCE_VT_REPAINT, &flags) == PT_OK && (flags & PT_CHANGED_STREAM));
    assert(pt_surface_begin(surface, PT_SOURCE_EMPTY, &flags) == PT_INVALID_STATE);
    assert(write(surface, "preview") == PT_OK && stateOf(surface).phase == PT_PHASE_PRIMING_VT);
    draw(target, surface, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_WAITING);
    assert(pt_surface_reset(surface, &flags) == PT_OK && stateOf(surface).phase == PT_PHASE_PRIMING_VT);
    assert(write(surface, "\x1b[?2026hheld") == PT_OK);
    assert(pt_surface_commit_initial_vt(surface, &flags) == PT_OK && flags == (PT_CHANGED_STREAM | PT_CHANGED_STATE));
    draw(target, surface, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_HELD);
    assert(pt_surface_commit_initial_vt(surface, nullptr) == PT_INVALID_STATE);
    assert(write(surface, "\x1b[?2026l") == PT_OK);
    draw(target, surface, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_DRAWN);
    assert(pt_surface_end(surface, PT_END_EOF, &flags) == PT_OK && stateOf(surface).phase == PT_PHASE_ENDED);
    assert(write(surface, "late") == PT_INVALID_STATE);
    draw(target, surface, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_DRAWN);
    assert(pt_surface_reset(surface, &flags) == PT_OK && stateOf(surface).phase == PT_PHASE_LIVE);
    assert(pt_surface_end(surface, PT_END_CANCEL, &flags) == PT_OK && stateOf(surface).phase == PT_PHASE_ENDED);
    assert(pt_surface_end(surface, PT_END_CANCEL, &flags) == PT_OK && !flags);
    assert(write(surface, "late") == PT_INVALID_STATE);
    draw(target, surface, PT_DRAW_FORCE, PT_FRAME_DRAWN);
    assert(pt_surface_scroll_to(surface, 0, &flags) == PT_OK);
    assert(pt_surface_reset(surface, &flags) == PT_OK && (flags & PT_CHANGED_STREAM));
    pt_surface_destroy(&surface);
    surface = openSurface(nullptr, PT_SOURCE_VT_REPAINT);
    assert(write(surface, "partial") == PT_OK);
    assert(pt_surface_end(surface, PT_END_EOF, &flags) == PT_OK && !(flags & PT_CHANGED_FRAME));
    assert(stateOf(surface).phase == PT_PHASE_ENDED);
    draw(target, surface, PT_DRAW_FORCE, PT_FRAME_WAITING);
    pt_target_destroy(&target);
    assert(state.cols == 80 && state.rows == 30 && state.cursor_visible);
    assert(state.measured && state.cell_width_px && state.cell_height_px);
    assert(state.viewport_active && state.visible_rows == 30 && state.total_rows == 30);
    pt_surface_destroy(&surface);
    assert(surface == nullptr);
    pt_surface_destroy(&surface);
    pt_surface_destroy(nullptr);
}

static void snapshotEncoding()
{
    pt_snapshot_info info;
    pt_config invalid{UINT16_MAX + 1u, 1};
    assert(pt_snapshot_from_vt(&invalid, nullptr, 0, nullptr, 0, &info) == PT_INVALID_ARG);
    assert(pt_snapshot_from_vt(nullptr, nullptr, 1, nullptr, 0, &info) == PT_INVALID_ARG);
    for (auto partial : {"", "prefix\xe7\x95", "\x1b[2;", "\x1b]2;title"}) Snapshot snapshot(partial, {16, 4});
}

static void splitStream()
{
    auto s = openSurface();
    auto initial = stateOf(s);
    assert(write(s, {}) == PT_OK && stateOf(s).revision == initial.revision);
    for (char c : std::string_view("\x1b[2;1Hé界e\u0301"))
        assert(write(s, {&c, 1}) == PT_OK);
    auto state = stateOf(s);
    assert(state.cursor_col == 4 && state.cursor_row == 1 && state.revision > initial.revision);
    size_t length{};
    assert(pt_surface_read_row_utf8(s, 1, nullptr, 0, &length) == PT_BUFFER_TOO_SMALL && length == 8);
    uint8_t row[9]{};
    row[8] = '!';
    assert(pt_surface_read_row_utf8(s, 1, row, 7, &length) == PT_BUFFER_TOO_SMALL && length == 8);
    assert(pt_surface_read_row_utf8(s, 1, row, 9, &length) == PT_OK && length == 8);
    assert(std::string_view(reinterpret_cast<char*>(row), 9) == "é界e\u0301!");
    assert(pt_surface_read_row_utf8(s, 0, nullptr, 0, &length) == PT_OK && length == 0);
    assert(pt_surface_read_row_utf8(s, 30, row, 9, &length) == PT_INVALID_ARG);
    pt_surface_destroy(&s);
}

static void orderedReplies()
{
    auto s = openSurface();
    pt_write_result out{};
    uint8_t buf[4];
    assert(write(s, "x", &out, nullptr, 1) == PT_INVALID_ARG);
    assert(pt_surface_write(s, nullptr, 1, buf, 4, &out, nullptr) == PT_INVALID_ARG);
    assert(write(s, "\x1b[6n") == PT_OK); // discard
    assert(write(s, "\x1b[6", &out) == PT_OK && !out.reply_remaining);
    pt_changed_flags changed{};
    assert(write(s, "n\x1b[4;7H\x1b[6n", &out, buf, 4, &changed) == PT_OK);
    assert(out.reply_len == 4 && out.reply_remaining == 8 && (changed & PT_CHANGED_CURSOR));
    std::string reply(reinterpret_cast<char*>(buf), out.reply_len);
    assert(write(s, "x\x1b[6n", &out) == PT_OK && out.reply_remaining == 14);
    while (out.reply_remaining) {
        assert(pt_surface_drain_replies(s, buf, 4, &out) == PT_OK);
        assert(out.reply_len);
        reply.append(reinterpret_cast<char*>(buf), out.reply_len);
    }
    assert(reply == "\x1b[1;1R\x1b[4;7R\x1b[4;8R");
    std::string flood;
    for (int i = 0; i < 12000; ++i) flood += "\x1b[6n";
    assert(write(s, flood) == PT_OK); // discarded replies don't consume queue space
    auto before = stateOf(s);
    assert(write(s, "x" + flood, &out) == PT_FAULTED);
    auto after = stateOf(s);
    assert(after.revision > before.revision && after.cursor_col == before.cursor_col + 1);
    assert(write(s, "x") == PT_FAULTED);
    assert(pt_surface_reset(s, &changed) == PT_FAULTED);
    assert(pt_surface_resize(s, 5, 5, 0, 0, &changed) == PT_FAULTED);
    assert(pt_surface_drain_replies(s, buf, 4, &out) == PT_FAULTED);
    pt_viewport vp{640, 480, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_FAULTED);
    pt_key_event key{.code = PT_KEY_ENTER};
    pt_key_result keyResult{1, 2, 3};
    assert(pt_surface_encode_key(s, &key, nullptr, 0, &keyResult) == PT_FAULTED);
    assert(!keyResult.written && !keyResult.outcome && !keyResult._reserved);
    size_t len = 123;
    assert(pt_surface_encode_paste(s, buf, 1, 0, nullptr, 0, &len) == PT_FAULTED && !len);
    pt_focus_result focus{1, {1, 2, 3}, 3};
    assert(pt_surface_set_focused(s, 1, 1, &focus) == PT_FAULTED && !focus.changed && !focus.report_len);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_FAULTED);
    pt_pointer_event teardown{.action = PT_POINTER_DISCARD_FRAME};
    pt_pointer_result effects{};
    assert(pt_surface_pointer(s, &teardown, &effects) == PT_OK && !effects.effects && !effects.changed && !effects.mapping_epoch);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
}

static void kittyPng()
{
    auto s = openSurface();
    auto upload = std::string("before\x1b_Ga=T,f=100,i=1,c=4,r=2,C=1;") + redPng + "\x1b\\\x1b[6nafter";
    assert(replies(s, upload) == "\x1b_Gi=1;OK\x1b\\\x1b[1;7R");
    assert(rowText(s, 0) == "beforeafter");
    // PNG §11.2.3 allows trailing bytes after the compressed stream in the final IDAT.
    assert(replies(s, "\x1b_Ga=t,i=2,f=100;"
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADklEQVR42mP4z8DwHwAFAAH/AKzlVB8AAAAASUVORK5CYII=\x1b\\") ==
        "\x1b_Gi=2;OK\x1b\\");
    pt_surface_destroy(&s);
}

static void kittyMultipart()
{
    auto s = openSurface();
    std::string png = redPng;
    const auto upload = "\x1b_Ga=t,t=d,f=100,i=1,m=1;" + png.substr(0, 32) + "\x1b\\" +
        "\x1b_Gm=1;" + png.substr(32, 32) + "\x1b\\\x1b_Gm=0;" + png.substr(64) + "\x1b\\";
    // Transport boundaries need not line up with APC, header, base64 or ST.
    std::string response;
    for (char c : upload) response += replies(s, {&c, 1});
    assert(response == "\x1b_Gi=1;OK\x1b\\" && replies(s, "\x1b[6n") == "\x1b[1;1R");
    assert(replies(s, "\x1b_Ga=p,i=1,C=1\x1b\\") == "\x1b_Gi=1;OK\x1b\\");
    assert(rowText(s, 0).empty());
    pt_surface_destroy(&s);
}

static void kittyLifecycle()
{
    auto s = openSurface();
    auto other = openSurface();
    const std::string upload = std::string("\x1b_Ga=t,i=1,f=100;") + redPng + "\x1b\\";
    constexpr auto place = "\x1b_Ga=p,i=1,C=1\x1b\\";
    constexpr auto ok = "\x1b_Gi=1;OK\x1b\\";
    assert(replies(s, upload) == ok);
    assert(replies(other, place).starts_with("\x1b_Gi=1;ENOENT"));
    assert(replies(other, upload) == ok);
    assert(replies(s, place) == ok);
    // d=A would also free the pixels if d=a left a visible placement.
    assert(replies(s, "\x1b_Ga=d,d=a\x1b\\\x1b_Ga=d,d=A\x1b\\").empty());
    assert(replies(s, place) == ok);
    assert(replies(s, "\x1b_Ga=d,d=I,i=1\x1b\\").empty());
    assert(replies(s, place).starts_with("\x1b_Gi=1;ENOENT") && replies(other, place) == ok);

    // Observe replacement by its intrinsic height: a 1x60 PNG spans three 20px rows.
    pt_changed_flags changed;
    assert(pt_surface_resize(other, 80, 30, 10, 20, &changed) == PT_OK);
    assert(replies(other, "\x1b_Ga=t,i=1,f=100;"
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAA8AQAAAACPiu1XAAAADElEQVR42mNgGBgAAAB4AAE1M26kAAAAAElFTkSuQmCC\x1b\\") == ok);
    assert(replies(other, "\x1b_Ga=p,i=1\x1b\\\x1b[6n") == "\x1b_Gi=1;OK\x1b\\\x1b[3;2R");
    assert(replies(other, "\x1b_Ga=d,d=A\x1b\\").empty());
    assert(replies(other, place).starts_with("\x1b_Gi=1;ENOENT"));
    pt_surface_destroy(&other);
    pt_surface_destroy(&s);
}

static void kittyQuietReplies()
{
    auto s = openSurface();
    const auto upload = std::string(",f=100,i=1;") + redPng + "\x1b\\";
    auto result = replies(s, "\x1b[6n\x1b_Ga=t,q=0" + upload + "\x1b[6n\x1b_Ga=t,q=1" + upload +
        "\x1b_Ga=p,i=2,q=1\x1b\\\x1b[6n\x1b_Ga=t,q=2" + upload + "\x1b_Ga=p,i=2,q=2\x1b\\\x1b[6n");
    assert(result == "\x1b[1;1R\x1b_Gi=1;OK\x1b\\\x1b[1;1R\x1b_Gi=2;ENOENT: image not found\x1b\\\x1b[1;1R\x1b[1;1R");
    pt_surface_destroy(&s);
}

static void kittyApartments()
{
    auto s = openSurface();
    const auto upload = std::string("\x1b_Ga=t,f=100,t=d,i=1;") + redPng + "\x1b\\";
    constexpr std::optional<DWORD> modes[]{std::nullopt, COINIT_APARTMENTTHREADED, COINIT_MULTITHREADED};
    for (auto mode : modes) {
        std::thread caller([&] {
            if (mode) assert(CoInitializeEx(nullptr, *mode) == S_OK);
            assert(replies(s, upload) == "\x1b_Gi=1;OK\x1b\\");
            if (mode) {
                APTTYPE type;
                APTTYPEQUALIFIER qualifier;
                assert(CoGetApartmentType(&type, &qualifier) == S_OK);
                if (*mode == COINIT_MULTITHREADED) assert(type == APTTYPE_MTA && qualifier == APTTYPEQUALIFIER_NONE);
                else assert(type == APTTYPE_STA || type == APTTYPE_MAINSTA);
                CoUninitialize();
            }
            // A leaked initialization would return S_FALSE or RPC_E_CHANGED_MODE.
            assert(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED) == S_OK);
            CoUninitialize();
        });
        caller.join();
    }
    pt_surface_destroy(&s);
}

static void kittyInvalidPng()
{
    auto s = openSurface();
    const std::string invalid[]{
        "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==", // GIF
        "iVBORw0K", // Shorter than the PNG signature.
        std::string(redPng, 28), // Truncated in IHDR.
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAElFTkSuQmCC", // Missing IDAT.
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAAElEQVQ1rwYeAAAAAElFTkSuQmCC", // Empty IDAT.
        // Invalid IHDR color type.
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAkAAABHdtTfAAAADUlEQVR42mP4z8DwHwAFAAH/VscvDQAAAABJRU5ErkJggg==",
        // Valid 1-bit PNGs: 8193x1, 1x8193, 2048x2049 (over 16 MiB expanded).
        "iVBORw0KGgoAAAANSUhEUgAAIAEAAAABAQAAAACx8nbzAAAAEUlEQVR42mNgGAWjYBSMXAAABAIAAWlqySsAAAAASUVORK5CYII=",
        "iVBORw0KGgoAAAANSUhEUgAAAAEAACABAQAAAAD408C4AAAAJ0lEQVR42u3BMQEAAADCoPVPbQwfoAAA"
        "AAAAAAAAAAAAAAAAAIC/AUACAAFZrYGoAAAAAElFTkSuQmCC",
        "iVBORw0KGgoAAAANSUhEUgAACAAAAAgBAQAAAABRgD04AAACFUlEQVR42u3BMQEAAADCoPVP7W0Ho" +
            std::string(680, 'A') + "DgDCXkAAcTuKaYAAAAASUVORK5CYII="
    };
    for (const auto& data : invalid) {
        auto reply = replies(s, "\x1b_Ga=T,i=9,f=100;" + data + "\x1b\\\x1b[6n");
        assert(reply.starts_with("\x1b_Gi=9;EINVAL") && reply.ends_with("\x1b\\\x1b[1;1R"));
        assert(replies(s, "\x1b_Ga=p,i=9\x1b\\").starts_with("\x1b_Gi=9;ENOENT"));
    }
    assert(replies(s, "live\x1b[6n") == "\x1b[1;5R" && rowText(s, 0) == "live");
    pt_surface_destroy(&s);
}

static void kittyUploadLimits()
{
    auto s = openSurface();
    // The maximum edge (8192x1) is inclusive.
    assert(replies(s, "\x1b_Ga=t,i=4,f=100;"
        "iVBORw0KGgoAAAANSUhEUgAAIAAAAAABAQAAAABeMB3NAAAAEUlEQVR42mNgGAWjYBSMWAAABAEAAZ9jU2EAAAAASUVORK5CYII=\x1b\\") ==
        "\x1b_Gi=4;OK\x1b\\");
    // The same red PNG with a zero-filled ancillary chunk before IDAT. The
    // two valid files differ by one encoded byte but have equal base64 lengths.
    assert(replies(s, "\x1b_Ga=t,i=1,f=100;iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAP//rnBySXY" +
        std::string(22369511, 'A') + "CZxVj4AAAADUlEQVR42mP4z8DwHwAFAAH/VscvDQAAAABJRU5ErkJggg==\x1b\\") ==
        "\x1b_Gi=1;OK\x1b\\"); // 16 MiB
    assert(replies(s, "\x1b_Ga=t,i=2,f=100;iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAP//r3BySXY" +
        std::string(22369513, 'A') + "Yf1Q+wAAAA1JREFUeNpj+M/A8B8ABQAB/1bHLw0AAAAASUVORK5CYII=\x1b\\")
        .starts_with("\x1b_Gi=2;EINVAL")); // 16 MiB + 1

    // At the APC limit Ghostty parses and rejects invalid data. Beyond it,
    // Ghostty discards the command through ST without producing a reply.
    const std::string payload(24 * 1024 * 1024, 'A');
    for (auto over : {false, true}) {
        assert(replies(s, "\x1b_Ga=t,i=3,f=100;").empty());
        assert(replies(s, payload).empty());
        if (over) assert(replies(s, "AAAA").empty());
        auto reply = replies(s, "\x1b\\");
        assert(over ? reply.empty() : reply.starts_with("\x1b_Gi=3;EINVAL"));
    }
    assert(replies(s, "safe\x1b[6n") == "\x1b[1;5R" && rowText(s, 0) == "safe");
    pt_surface_destroy(&s);
}

static void checkIndirectMediaDisabled(pt_surface* s)
{
    for (auto medium : {'f', 't', 's'}) {
        auto command = std::string("\x1b_Ga=t,i=2,f=100,t=") + medium + ";dGVzdA==\x1b\\";
        assert(replies(s, command) == "\x1b_Gi=2;EINVAL: unsupported medium\x1b\\");
    }
}

static std::string storageLimitUpload()
{
    // 2048x2048 1-bit black PNG expands to exactly 16 MiB of RGBA.
    return "\x1b_Ga=t,f=100,i=7;iVBORw0KGgoAAAANSUhEUgAACAAAAAgAAQAAAACa3O6dAAACFUlEQVR42u3BMQEAAADCoPVP7W0Ho" +
        std::string(680, 'A') + "N4ACHgAAfotprsAAAAASUVORK5CYII=\x1b\\";
}

static void kittySnapshot()
{
    Snapshot snapshot("saved\x1b_Ga=t,i=8,f=32,s=1,v=1;/wAA/w==\x1b\\" + storageLimitUpload(), {16, 4});
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(replies(s, std::string_view(snapshot.bytes).substr(0, snapshot.ready)).empty());
    auto ready = stateOf(s);
    assert(ready.phase == PT_PHASE_READY && rowText(s, 0) == "saved");
    assert(replies(s, snapshot.bytes.substr(snapshot.ready) + "\x1b_Ga=p,i=7,C=1,c=1,r=1\x1b\\!\x1b[6n") ==
        "\x1b_Gi=7;OK\x1b\\\x1b[1;7R");
    auto live = stateOf(s);
    assert(live.phase == PT_PHASE_LIVE && live.restored_primary_rows == ready.restored_primary_rows);
    assert(live.snapshot_bytes == snapshot.bytes.size() && rowText(s, 0) == "saved!");
    assert(replies(s, "\x1b_Ga=p,i=8,C=1\x1b\\").starts_with("\x1b_Gi=8;ENOENT"));
    checkIndirectMediaDisabled(s);
    pt_surface_destroy(&s);
}

static void kittySnapshotContinuation()
{
    const std::string start = "\x1b_Ga=t,i=3,f=100;";
    const std::string png = redPng;
    Snapshot partial(start + png.substr(0, 17));
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(replies(s, partial.bytes + png.substr(17) + "\x1b\\") == "\x1b_Gi=3;OK\x1b\\");
    pt_surface_destroy(&s);

    Snapshot pending(start);
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(replies(s, pending.bytes).empty());
    assert(replies(s, std::string(24 * 1024 * 1024 + 4, 'A')).empty());
    assert(replies(s, "\x1b\\").empty());
    assert(replies(s, "live\x1b[6n" + start + png + "\x1b\\") == "\x1b[1;5R\x1b_Gi=3;OK\x1b\\");
    assert(rowText(s, 0) == "live");
    pt_surface_destroy(&s);
}

static void kittyStorage()
{
    const auto full = storageLimitUpload();
    auto s = openSurface();
    checkIndirectMediaDisabled(s);
    assert(replies(s, full) == "\x1b_Gi=7;OK\x1b\\");
    assert(replies(s, "\x1b[?1049h" + full) == "\x1b_Gi=7;OK\x1b\\");
    assert(replies(s, "\x1b_Ga=t,i=8,f=32,s=1,v=1;/wAA/w==\x1b\\") == "\x1b_Gi=8;OK\x1b\\");
    assert(replies(s, "\x1b_Ga=p,i=7,C=1\x1b\\").starts_with("\x1b_Gi=7;ENOENT"));
    assert(replies(s, "\x1b[?1049l\x1b_Ga=p,i=7,C=1\x1b\\") == "\x1b_Gi=7;OK\x1b\\");
    pt_changed_flags changed;
    assert(pt_surface_reset(s, &changed) == PT_OK);
    checkIndirectMediaDisabled(s);
    assert(replies(s, "\x1b_Ga=p,i=7,C=1\x1b\\").starts_with("\x1b_Gi=7;ENOENT"));
    assert(replies(s, full) == "\x1b_Gi=7;OK\x1b\\");
    pt_surface_destroy(&s);
}

static void gridAndModes()
{
    pt_surface* s{};
    pt_config config{65536, 1, 0};
    assert(pt_surface_create(&config, &s) == PT_INVALID_ARG && !s);
    config = {8, 3, 0};
    s = openSurface(&config);
    assert(stateOf(s).cols == 8 && stateOf(s).rows == 3);
    pt_changed_flags changed{};
    assert(pt_surface_resize(s, 0, 1, 0, 0, &changed) == PT_INVALID_ARG);
    assert(pt_surface_resize(s, 1, 65536, 0, 0, &changed) == PT_INVALID_ARG);
    assert(pt_surface_resize(s, 5, 2, 9, 17, &changed) == PT_OK && (changed & PT_CHANGED_GRID_SIZE));
    auto state = stateOf(s);
    assert(state.cols == 5 && state.rows == 2 && state.cell_width_px == 9 && state.cell_height_px == 17);

    assert(write(s, "\x1b[?1049h\x1b[?1;66;1000;1004;2004;2026;9001h\x1b[?25l12345", nullptr, nullptr, 0, &changed) == PT_OK);
    assert(changed & PT_CHANGED_MODES);
    state = stateOf(s);
    assert(state.active_screen == PT_ALTERNATE && state.render_hold && !state.cursor_visible && state.cursor_pending_wrap);
    assert(state.input_modes == (PT_DECCKM | PT_DECKPAM | PT_MOUSE_TRACKING | PT_FOCUS_REPORTING |
        PT_BRACKETED_PASTE | PT_WIN32_INPUT | PT_AUTOREPEAT));
    assert(write(s, "\x1b[?8l", nullptr, nullptr, 0, &changed) == PT_OK && (changed & PT_CHANGED_MODES));
    assert(!(stateOf(s).input_modes & PT_AUTOREPEAT));
    assert(write(s, "\x1b[>4;2m", nullptr, nullptr, 0, &changed) == PT_OK && (changed & PT_CHANGED_MODES));
    assert(stateOf(s).input_modes & PT_MODIFY_OTHER_KEYS_2);
    assert(pt_surface_reset(s, &changed) == PT_OK && (changed & PT_CHANGED_MODES) && (changed & PT_CHANGED_FRAME));
    assert(!stateOf(s).render_hold && stateOf(s).input_modes == PT_AUTOREPEAT && stateOf(s).active_screen == PT_PRIMARY);
    assert(write(s, "\x1b[?1h\x1b[4;") == PT_OK);
    pt_surface_destroy(&s);
    pt_appearance disabled{.disable_scrollback = 1};
    config = {0, 0, &disabled};
    s = openSurface(&config);
    assert(write(s, "3H") == PT_OK && stateOf(s).input_modes == PT_AUTOREPEAT && stateOf(s).cursor_col == 2);
    assert(write(s, std::string(60, '\n')) == PT_OK && stateOf(s).total_rows == 30);
    pt_surface_destroy(&s);
}

static void snapshotHandoff()
{
    Snapshot snapshot("\x1b[?2048;2004h\x1b[6n\x1b[48;2;18;52;86m X\xe7\x95", {16, 4});
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    pt_target* target;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    auto before = stateOf(s);
    pt_changed_flags flags;
    assert(before.phase == PT_PHASE_READING_SNAPSHOT && pt_surface_reset(s, &flags) == PT_INVALID_STATE);
    pt_write_result result;
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready - 1), &result) == PT_OK && !result.reply_remaining);
    assert(write(s, {}) == PT_OK && stateOf(s).phase == PT_PHASE_READING_SNAPSHOT);
    draw(target, s, PT_DRAW_INSPECT | PT_DRAW_FORCE, PT_FRAME_WAITING);
    assert(write(s, snapshot.bytes.substr(snapshot.ready - 1, 1), &result, nullptr, 0, &flags) == PT_OK);
    auto ready = stateOf(s);
    assert(ready.phase == PT_PHASE_READY && ready.snapshot_bytes == snapshot.ready && ready.revision > before.revision);
    assert(ready.cols == 16 && ready.rows == 4 && ready.cursor_col == 2 && ready.input_modes == (PT_BRACKETED_PASTE | PT_AUTOREPEAT));
    assert(!result.reply_remaining && (flags & PT_CHANGED_STREAM) && !(flags & PT_CHANGED_FRAME));
    assert(rowText(s, 0) == " X" && pt_surface_scroll_to(s, 0, &flags) == PT_INVALID_STATE);
    assert(pt_surface_reset(s, &flags) == PT_INVALID_STATE);
    draw(target, s, PT_DRAW_FORCE, PT_FRAME_WAITING);
    auto frame = draw(target, s, PT_DRAW_INSPECT, PT_FRAME_DRAWN);
    assert(frame.state.revision == ready.revision && readPixels(target, frame)[0] == 0xff123456);
    // A host appearance update must not combine a frozen palette and newer
    // metrics in the same inspected frame. FINISH adopts the whole update.
    pt_appearance updated{.font_size_dip = 24, .custom_colors = 1, .background = {17, 34, 51}};
    assert(pt_surface_set_appearance(s, &updated, nullptr) == PT_OK);
    pt_viewport resized{600, 320, 1.5f, 1.5f};
    assert(pt_surface_set_viewport(s, &resized, nullptr) == PT_OK);
    auto inspected = draw(target, s, PT_DRAW_FORCE | PT_DRAW_INSPECT, PT_FRAME_DRAWN);
    assert(inspected.text.viewport.scale_x == frame.viewport.scale_x && inspected.text.viewport.width_px == frame.viewport.width_px);
    assert(inspected.state.cell_height_px == ready.cell_height_px && readPixels(target, inspected).back() == 0xff0c0c0c);
    uint8_t reply[32];
    assert(write(s, snapshot.bytes.substr(snapshot.ready) + "\x8c!\x1b[6n", &result, reply, sizeof reply, &flags) == PT_OK);
    auto live = stateOf(s);
    assert(ready.mapping_epoch && live.mapping_epoch != ready.mapping_epoch);
    assert(live.phase == PT_PHASE_LIVE && live.snapshot_bytes == snapshot.bytes.size() && live.revision > ready.revision);
    assert((flags & PT_CHANGED_STREAM) && (flags & PT_CHANGED_FRAME) && rowText(s, 0) == " X界!");
    assert(!result.reply_remaining && std::string_view(reinterpret_cast<char*>(reply), result.reply_len) == "\x1b[1;6R");
    auto presented = draw(target, s, 0, PT_FRAME_DRAWN);
    assert(presented.state.cell_height_px > ready.cell_height_px && readPixels(target, presented).back() == 0xff112233);
    assert(pt_surface_end(s, PT_END_CANCEL, nullptr) == PT_OK && stateOf(s).phase == PT_PHASE_ENDED);
    draw(target, s, PT_DRAW_FORCE, PT_FRAME_DRAWN);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
}

static void validateAppearance()
{
    auto s = openSurface();
    auto before = stateOf(s);
    auto reject = [&](pt_appearance appearance) {
        pt_layout_result layout{1, -1};
        assert(pt_surface_set_appearance(s, &appearance, &layout) == PT_INVALID_ARG);
        assert(!layout.changed && !layout.graphics_hr && stateOf(s).revision == before.revision);
        pt_config config{10, 1, &appearance};
        pt_surface* failed;
        assert(pt_surface_create(&config, &failed) == PT_INVALID_ARG && !failed);
    };
    for (float size : {-1.f, 257.f, INFINITY, NAN}) reject({.font_size_dip = size});
    reject({.font_weight = 1001});
    const uint8_t malformed[]{0xc0, 0x80};
    reject({malformed, sizeof malformed});
    reject({malformed, SIZE_MAX});
    pt_rgb palette[16]{};
    reject({.palette = palette});
    reject({.palette = palette, .palette_count = 15});
    reject({.palette_count = 16});
    reject({.palette_count = 256});
    reject({.default_cursor_style = 4});
    reject({.disable_scrollback = 2});
    reject({.custom_colors = 2});
    reject({._reserved0 = 1});
    reject({._reserved1 = 1});
    reject({._reserved2 = 1});
    reject({.custom_selection = 2});
    reject({._reserved3 = 1});
    pt_appearance black{.custom_selection = 1};
    assert(pt_surface_set_appearance(s, &black, nullptr) == PT_OK);
    assert(write(s, "ok") == PT_OK && rowText(s, 0) == "ok");
    pt_surface_destroy(&s);
}

static void snapshotChunkBoundaries()
{
    Snapshot snapshot("\x1b[6n\x1b[3;", {12, 4});
    for (size_t step : {size_t(1), size_t(113), snapshot.bytes.size()}) {
        auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
        pt_write_result out;
        size_t offset = 0;
        while (offset + step < snapshot.bytes.size()) {
            assert(write(s, snapshot.bytes.substr(offset, step), &out) == PT_OK && !out.reply_remaining);
            offset += step;
        }
        assert(write(s, snapshot.bytes.substr(offset) + "1Honce\x1b[6n", &out) == PT_OK && out.reply_remaining == 6);
        assert(stateOf(s).snapshot_bytes == snapshot.bytes.size() && rowText(s, 2) == "once");
        uint8_t reply[8];
        assert(pt_surface_drain_replies(s, reply, sizeof reply, &out) == PT_OK && !out.reply_remaining);
        assert(std::string_view(reinterpret_cast<char*>(reply), out.reply_len) == "\x1b[3;5R");
        pt_surface_destroy(&s);
    }
}

static void snapshotReflow()
{
    Snapshot snapshot(numberedHistory(68) + "\x1b[?1049h\x1b[?2026h\x1b[Halt\x1b[2;", {80, 4});
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    auto state = stateOf(s);
    pt_viewport vp{8 * state.cell_width_px, 5 * state.cell_height_px, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    auto bytes = std::string_view(snapshot.bytes);
    assert(write(s, bytes.substr(0, snapshot.ready)) == PT_OK);
    auto ready = stateOf(s);
    assert(ready.cols == 80 && ready.rows == 4 && ready.render_hold && ready.active_screen == PT_ALTERNATE);
    assert(rowText(s, 0) == "alt" && !ready.restored_primary_rows);
    pt_target* target;
    pt_frame frame;
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    assert(pt_target_draw(target, s, PT_DRAW_FORCE | PT_DRAW_INSPECT, &frame) == PT_OK && frame.outcome == PT_FRAME_HELD);

    pt_appearance appearance{.font_size_dip = 18, .custom_colors = 1, .background = {24, 48, 72}};
    assert(pt_surface_set_appearance(s, &appearance, nullptr) == PT_OK);
    auto measured = stateOf(s);
    vp = {96 * measured.cell_width_px, 6 * measured.cell_height_px, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(stateOf(s).cols == 80 && stateOf(s).render_hold && rowText(s, 0) == "alt");
    auto middle = snapshot.ready + (bytes.size() - snapshot.ready) / 2;
    assert(write(s, bytes.substr(snapshot.ready, middle - snapshot.ready)) == PT_OK);
    auto partial = stateOf(s);
    assert(partial.phase == PT_PHASE_READY && partial.cols == 80 && partial.restored_primary_rows > 0);
    assert(partial.snapshot_bytes > snapshot.ready && partial.snapshot_bytes <= middle && rowText(s, 0) == "alt");
    pt_changed_flags flags;
    pt_write_result out;
    assert(write(s, snapshot.bytes.substr(middle) + "1Hlive\x1b[6n", &out, nullptr, 0, &flags) == PT_OK);
    assert(out.reply_remaining == 6 && !(flags & PT_CHANGED_FRAME) && (flags & PT_CHANGED_GRID_SIZE));
    auto live = stateOf(s);
    assert(live.phase == PT_PHASE_LIVE && live.cols == 96 && live.rows == 6 && live.render_hold);
    assert(live.restored_primary_rows > partial.restored_primary_rows && live.snapshot_bytes == bytes.size());
    assert(rowText(s, 0) == "alt" && rowText(s, 1) == "live");
    assert(pt_target_draw(target, s, PT_DRAW_FORCE, &frame) == PT_OK && frame.outcome == PT_FRAME_HELD);
    assert(write(s, "\x1b[?2026l") == PT_OK);
    assert(pt_target_draw(target, s, 0, &frame) == PT_OK && frame.outcome == PT_FRAME_DRAWN);
    assert(readPixels(target, frame).back() == 0xff183048);
    assert(write(s, "\x1b[?1049l") == PT_OK && stateOf(s).total_rows >= 2101);
    for (unsigned row = 0; row < 2100; row += 6) {
        assert(pt_surface_scroll_to(s, row, &flags) == PT_OK);
        for (unsigned i = 0; i < 6; ++i) {
            char line[32];
            std::snprintf(line, sizeof line, "%04u-abcdefgWRAPPED", row + i + 1);
            assert(rowText(s, i) == std::string(line).insert(5, 68, 'x'));
        }
    }
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
}

static void snapshotScrollbackPolicy()
{
    Snapshot snapshot(numberedHistory(68), {80, 4});
    auto prefix = std::string_view(snapshot.bytes).substr(0, snapshot.bytes.size() - 1);
    for (uint8_t disabled : {uint8_t(0), uint8_t(1)}) {
        pt_appearance policy{.scrollback_rows = 50, .disable_scrollback = disabled};
        pt_config config{80, 4, &policy};
        auto s = openSurface(&config, PT_SOURCE_SNAPSHOT);
        assert(write(s, prefix) == PT_OK);
        auto partial = stateOf(s);
        assert(partial.phase == PT_PHASE_READY && partial.total_rows < 500);
        if (disabled) assert(partial.total_rows == partial.visible_rows);
        else assert(partial.total_rows > partial.visible_rows);
        assert(write(s, snapshot.bytes.substr(prefix.size())) == PT_OK);
        assert(stateOf(s).total_rows == partial.total_rows);
        pt_surface_destroy(&s);
    }
    for (bool raiseBeforeReady : {false, true}) {
        pt_appearance policy{.scrollback_rows = raiseBeforeReady ? 50u : 10000u};
        pt_config config{80, 4, &policy};
        auto s = openSurface(&config, PT_SOURCE_SNAPSHOT);
        // READY installs the current policy. Pages pruned by an earlier cap cannot be recovered.
        if (raiseBeforeReady) assert(pt_surface_set_appearance(s, nullptr, nullptr) == PT_OK);
        assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
        auto ready = stateOf(s);
        // 4,200 encoded physical rows fit the final 2,200-row limit only
        // after reflow. A lower limit requested after READY must not prune them first.
        policy.scrollback_rows = 2200;
        pt_viewport vp{96 * ready.cell_width_px, 6 * ready.cell_height_px, 1, 1};
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        assert(pt_surface_set_appearance(s, &policy, nullptr) == PT_OK);
        assert(write(s, snapshot.bytes.substr(snapshot.ready)) == PT_OK);
        assert(stateOf(s).total_rows == 2101);
        pt_changed_flags flags;
        assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK && rowText(s, 0).starts_with("0001-"));
        assert(write(s, std::string(500, '\n')) == PT_OK && stateOf(s).total_rows < 2601);
        pt_surface_destroy(&s);
    }
}

static void snapshotFailures()
{
    Snapshot snapshot("evidence", {12, 4});
    auto corrupt = snapshot.bytes;
    corrupt.front() ^= 1;
    auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(write(s, corrupt) == PT_FAULTED);
    assert(pt_surface_begin(s, PT_SOURCE_SNAPSHOT, nullptr) == PT_FAULTED);
    assert(stateOf(s).phase == PT_PHASE_READING_SNAPSHOT && !stateOf(s).snapshot_bytes);
    assert(write(s, {}) == PT_FAULTED && !stateOf(s).snapshot_bytes);
    assert(write(s, snapshot.bytes) == PT_FAULTED);
    pt_surface_destroy(&s);

    for (size_t length : {snapshot.ready - 1, snapshot.ready, snapshot.bytes.size() - 1}) {
        s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
        assert(write(s, snapshot.bytes.substr(0, length)) == PT_OK);
        auto before = stateOf(s);
        assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_FAULTED);
        assert(write(s, snapshot.bytes.substr(length) + "bad") == PT_FAULTED);
        assert(stateOf(s).revision == before.revision);
        assert(rowText(s, 0) == (length < snapshot.ready ? "" : "evidence"));
        pt_surface_destroy(&s);
    }

    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
    auto suffix = snapshot.bytes.substr(snapshot.ready);
    suffix.back() ^= 1;
    assert(write(s, suffix + "BAD\x1b[6n") == PT_FAULTED);
    assert(rowText(s, 0) == "evidence" && stateOf(s).phase == PT_PHASE_READY);
    pt_surface_destroy(&s);
}

static void relativeScroll()
{
    pt_config config{12, 4};
    auto s = openSurface(&config);
    pt_changed_flags flags;
    auto empty = stateOf(s);
    for (int64_t delta : {int64_t(-1), INT64_MIN, int64_t(1), INT64_MAX}) {
        assert(pt_surface_scroll_by(s, delta, &flags) == PT_OK && !flags);
        assert(stateOf(s).revision == empty.revision && stateOf(s).viewport_active);
    }
    assert(write(s, "0\r\n1\r\n2\r\n3\r\n4\r\n5\r\n6\r\n7") == PT_OK);
    assert(stateOf(s).viewport_active && rowText(s, 0) == "4");
    auto before = stateOf(s);
    assert(pt_surface_scroll_by(s, -2, &flags) == PT_OK && rowText(s, 0) == "2");
    assert(flags == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_SCROLLBAR));
    assert(pt_surface_scroll_by(s, 1, &flags) == PT_OK && rowText(s, 0) == "3");
    assert(pt_surface_scroll_by(s, INT64_MIN, &flags) == PT_OK && stateOf(s).scroll_offset == 0);
    assert(pt_surface_scroll_by(s, -1, &flags) == PT_OK && !flags);
    assert(pt_surface_scroll_by(s, INT64_MAX, &flags) == PT_OK && stateOf(s).viewport_active);
    assert(pt_surface_scroll_by(s, 0, &flags) == PT_OK && !flags);
    assert(stateOf(s).revision == before.revision + 4 && stateOf(s).mapping_epoch == before.mapping_epoch);
    assert(write(s, "\r\n8") == PT_OK && rowText(s, 0) == "5");
    pt_surface_destroy(&s);
}

static pt_pointer_result pointer(pt_surface* s, pt_pointer_event event)
{
    pt_pointer_result result{};
    assert(pt_surface_pointer(s, &event, &result) == PT_OK);
    assert(result.mapping_epoch == stateOf(s).mapping_epoch);
    assert(bool(result.effects & PT_POINTER_AUTOSCROLL) == bool(result.autoscroll_interval_ms));
    assert(result.byte_count <= PT_POINTER_PACKET_BYTES && result.copies <= PT_POINTER_MAX_COPIES);
    assert(bool(result.byte_count) == bool(result.copies));
    if (!(event.flags & PT_POINTER_FLAG_ALLOW_REPORT)) assert(!result.byte_count);
    return result;
}

static pt_pointer_result wheel(pt_surface* s, int32_t delta, uint32_t lines = 1)
{
    return pointer(s, {.action = PT_POINTER_WHEEL, .wheel_delta = delta, .wheel_lines = lines});
}

static void wheelScroll()
{
    pt_config config{12, 4};
    auto s = openSurface(&config);
    auto empty = wheel(s, 20);
    assert(empty.effects == PT_POINTER_HANDLED && !empty.changed);
    assert(write(s, numberedHistory()) == PT_OK);
    auto bottom = stateOf(s);
    auto part = wheel(s, 20, 3);
    assert(part.effects == PT_POINTER_HANDLED && !part.changed && stateOf(s).revision == bottom.revision);
    assert(wheel(s, 20, 3).changed == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_SCROLLBAR));
    assert(stateOf(s).scroll_offset == bottom.scroll_offset - 1);
    assert(!wheel(s, 40).changed && !wheel(s, 40).changed && wheel(s, 40).changed);
    assert(!wheel(s, -80).changed && wheel(s, 120).changed); // Reverse immediately.
    assert(stateOf(s).scroll_offset == bottom.scroll_offset - 3);
    assert(!wheel(s, 80).changed && !wheel(s, 20, 2).changed); // Setting change.
    assert(!wheel(s, 120, 0).effects && !wheel(s, 40, 2).changed);
    assert(wheel(s, 120, PT_WHEEL_PAGE).changed && wheel(s, 120, 500).changed);
    assert(stateOf(s).scroll_offset == bottom.scroll_offset - 11);
    pt_changed_flags flags;
    assert(!wheel(s, 80).changed && pt_surface_scroll_by(s, -1, &flags) == PT_OK && !wheel(s, 40).changed);
    pointer(s, {.action = PT_POINTER_CANCEL});
    assert(!wheel(s, 80).changed && pt_surface_scroll_to(s, 1, &flags) == PT_OK && !wheel(s, 40).changed);
    assert(wheel(s, 120).changed && !stateOf(s).scroll_offset);
    assert(write(s, "\x1b[?1049h") == PT_OK);
    auto alt = stateOf(s);
    assert(!wheel(s, INT32_MAX, UINT32_MAX - 1).changed && stateOf(s).revision == alt.revision);
    assert(write(s, "\x1b[?1049l") == PT_OK && !wheel(s, 80).changed);
    assert(wheel(s, INT32_MIN, PT_WHEEL_PAGE).changed && stateOf(s).viewport_active);
    assert(!wheel(s, -100).changed && write(s, "\r\n") == PT_OK);
    assert(wheel(s, INT32_MAX, PT_WHEEL_PAGE).changed && !stateOf(s).scroll_offset);
    pt_surface_destroy(&s);
}

static std::string selected(pt_surface* s)
{
    size_t n = SIZE_MAX;
    auto status = pt_surface_read_selection_utf8(s, nullptr, 0, &n);
    if (!n) {
        assert(status == PT_OK);
        return {};
    }
    assert(status == PT_BUFFER_TOO_SMALL && stateOf(s).has_selection);
    std::string text(n, '?');
    auto buf = reinterpret_cast<uint8_t*>(text.data());
    assert(pt_surface_read_selection_utf8(s, buf, text.size() - 1, &n) == PT_BUFFER_TOO_SMALL && n == text.size());
    assert(pt_surface_read_selection_utf8(s, buf, text.size(), &n) == PT_OK && n == text.size());
    return text;
}

static void expectProgram(pt_surface* s, uint32_t expected, std::string_view text = {})
{
    std::string buffer(text.size(), '?');
    size_t length;
    uint32_t value;
    assert(pt_surface_take_request(s, PT_REQUEST_PROGRAM_WRITE, reinterpret_cast<uint8_t*>(buffer.data()),
        buffer.size(), &length, &value) == PT_OK);
    assert(value == expected && length == text.size() && buffer == text);
}

static void programClipboard()
{
    auto s = openSurface();
    pt_focus_result focus;
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
    pt_changed_flags flags;
    constexpr auto copy = "\x1b]52;c;QQ==\a";
    assert(write(s, copy, nullptr, nullptr, 0, &flags) == PT_OK && !(flags & PT_CHANGED_CLIPBOARD_WRITE));
    expectProgram(s, PT_REQUEST_ABSENT);
    assert(pt_surface_set_interaction(s, 1) == PT_OK);
    assert(write(s, copy, nullptr, nullptr, 0, &flags) == PT_OK && (flags & PT_CHANGED_CLIPBOARD_WRITE));
    expectProgram(s, PT_REQUEST_TEXT, "A");
    expectProgram(s, PT_REQUEST_ABSENT);
    pt_surface_destroy(&s);
}

static pt_surface* openProgramClipboard(uint32_t source = PT_SOURCE_EMPTY)
{
    auto s = openSurface(nullptr, source);
    pt_focus_result focus;
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK && pt_surface_set_interaction(s, 1) == PT_OK);
    return s;
}

static void mixedClipboardProtocols()
{
    auto s = openProgramClipboard();
    struct Case { std::string_view command; uint32_t disposition; std::string_view text; };
    constexpr Case cases[]{
        {"\x1b]52;;\a", PT_REQUEST_CLEAR, ""}, {"\x1b]52;c;\x1b\\", PT_REQUEST_CLEAR, ""},
        {"\x1b]52;;55WM\x1b\\", PT_REQUEST_TEXT, "界"}, {"\x1b]52;c;55WM\a", PT_REQUEST_TEXT, "界"},
    };
    for (auto [command, disposition, text] : cases) {
        const std::string mixed = "\x1b[6n" + std::string(command) +
            "\x1b]52;c;?\a\x1b]1337;Copy=:QQ==\x1b\\\x1b]5522;type=write:id=w\x1b\\\x1b[6n"
            "\x1b]5522;type=wdata:mime=dGV4dC9wbGFpbg==;Qg==\x1b\\\x1b]5522;type=wdata\x1b\\"
            "\x1b]5522;type=read:id=r;dGV4dC9wbGFpbg==\x1b\\\x1b[6n";
        for (size_t split = 0; split < mixed.size(); ++split) {
            std::string response;
            if (!split) {
                for (char byte : mixed) response += replies(s, {&byte, 1});
            } else {
                response = replies(s, std::string_view(mixed).substr(0, split));
                response += replies(s, std::string_view(mixed).substr(split));
            }
            assert(response == "\x1b[1;1R\x1b]5522;type=write:status=ENOSYS:id=w\x1b\\\x1b[1;1R"
                "\x1b]5522;type=read:status=EPERM:id=r\x1b\\\x1b[1;1R");
            expectProgram(s, disposition, text);
        }
    }
    pt_surface_destroy(&s);
}

static void programClipboardValidation()
{
    auto s = openProgramClipboard();
    for (auto rejected : {"52;p;QQ==", "52;s;QQ==", "52;q;QQ==", "52;cc;QQ==", "52;c0;QQ==",
             "52;0;QQ==", "52;C;QQ==", "052;c;QQ==", "52;c;%%%", "52;;/w==", "52;c;QQBC"}) {
        assert(replies(s, "\x1b]52;c;Qg==\a\x1b]" + std::string(rejected) + "\a").empty());
        expectProgram(s, PT_REQUEST_TEXT, "B");
    }
    constexpr size_t limit = 1024 * 1024;
    std::string payload = "\x1b]52;c;";
    for (size_t i = 0; i < limit / 3; ++i) payload += "QUFB";
    assert(replies(s, payload + "QQ==\a").empty());
    expectProgram(s, PT_REQUEST_TEXT, std::string(limit, 'A'));
    assert(replies(s, payload + "QUE=\a\x1b[6n") == "\x1b[1;1R");
    expectProgram(s, PT_REQUEST_ABSENT);
    pt_surface_destroy(&s);
}

// Split the same command at ESC, OSC start, the selector and the armed payload.
static constexpr std::string_view osc52Write = "\x1b]52;c;Qg==\a";
static constexpr struct { std::string_view command; size_t split; } interruptedWrites[]{
    {osc52Write, 1}, {osc52Write, 2}, {osc52Write, 3}, {osc52Write, 5}, {osc52Write, 7},
    {"\x1b[\x9d" "52;c;Qg==\a", 2}, // C1 OSC inside a partial CSI.
};

static void programClipboardLifetime()
{
    auto s = openSurface();
    pt_focus_result focus;
    pt_changed_flags flags;
    assert(pt_surface_set_interaction(s, 2) == PT_INVALID_ARG);
    assert(pt_surface_set_interaction(s, 1) == PT_OK);
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
    for (bool permission : {false, true}) {
        auto setEligible = [&](bool value) {
            if (permission) assert(pt_surface_set_interaction(s, value) == PT_OK);
            else assert(pt_surface_set_focused(s, value, 0, &focus) == PT_OK);
        };
        for (auto [command, split] : interruptedWrites) {
            for (bool eligibleAtStart : {false, true}) {
                assert(write(s, "\x1b]52;;QQ==\a") == PT_OK);
                if (!eligibleAtStart) setEligible(false);
                assert(write(s, command.substr(0, split)) == PT_OK);
                if (eligibleAtStart) setEligible(false);
                setEligible(true);
                assert(write(s, command.substr(split), nullptr, nullptr, 0, &flags) == PT_OK);
                assert(!(flags & PT_CHANGED_CLIPBOARD_WRITE));
                expectProgram(s, PT_REQUEST_ABSENT);
            }
            assert(write(s, command.substr(0, split)) == PT_OK && write(s, command.substr(split)) == PT_OK);
            expectProgram(s, PT_REQUEST_TEXT, "B");
        }
        // A new live ESC can restart an inherited CSI without reaching ground first.
        setEligible(false);
        assert(write(s, "\x1b[") == PT_OK);
        setEligible(true);
        assert(write(s, osc52Write) == PT_OK);
        expectProgram(s, PT_REQUEST_TEXT, "B");
    }
    for (auto cancel : {"\x18", "\x1a"}) {
        assert(write(s, "\x1b]52;;QQ==\a\x1b]2;title" + std::string(cancel)) == PT_OK);
        expectProgram(s, PT_REQUEST_TEXT, "A");
        for (size_t split : {6u, 7u, 11u}) {
            assert(write(s, "\x1b]52;;QQ==\a") == PT_OK);
            assert(write(s, osc52Write.substr(0, split)) == PT_OK);
            assert(write(s, std::string(cancel) + "\x1b]1337;Copy=:Qw==\a") == PT_OK);
            expectProgram(s, PT_REQUEST_TEXT, "A");
        }
        assert(write(s, "\x1b]52;;QQ==" + std::string(cancel) + "\x1b]52;c;Qw==\a") == PT_OK);
        expectProgram(s, PT_REQUEST_TEXT, "C");
    }
    for (bool ris : {true, false}) {
        assert(write(s, "\x1b]52;;QQ==\a\x1b]52;c;") == PT_OK);
        if (ris) assert(write(s, "\x1b" "c") == PT_OK);
        else assert(pt_surface_reset(s, &flags) == PT_OK);
        assert(write(s, "\x1b]1337;Copy=:QQ==\a") == PT_OK);
        expectProgram(s, PT_REQUEST_ABSENT);
        assert(write(s, "\x1b]52;;Qw==\a") == PT_OK);
        expectProgram(s, PT_REQUEST_TEXT, "C");
    }
    for (auto end : {PT_END_EOF, PT_END_CANCEL}) {
        assert(write(s, "\x1b]52;;QQ==\a") == PT_OK);
        assert(pt_surface_end(s, end, &flags) == PT_OK);
        expectProgram(s, PT_REQUEST_ABSENT);
        assert(pt_surface_reset(s, &flags) == PT_OK);
    }
    pt_surface_destroy(&s);
}

static void programClipboardRestore()
{
    for (auto source : {PT_SOURCE_VT_REPAINT, PT_SOURCE_SNAPSHOT}) {
        for (auto [command, split] : interruptedWrites) {
            for (bool fresh : {false, true}) {
                auto s = openProgramClipboard(source);
                std::string initial = "\x1b]52;;QQ==\a" + std::string(command.substr(0, split));
                std::string suffix(command.substr(split));
                if (fresh) suffix += "\x1b]52;;Qw==\a";
                if (source == PT_SOURCE_SNAPSHOT) suffix = Snapshot(initial).bytes + suffix;
                else {
                    assert(write(s, initial) == PT_OK);
                    assert(pt_surface_commit_initial_vt(s, nullptr) == PT_OK);
                }
                pt_changed_flags flags;
                assert(write(s, suffix, nullptr, nullptr, 0, &flags) == PT_OK);
                assert(bool(flags & PT_CHANGED_CLIPBOARD_WRITE) == fresh);
                if (fresh) expectProgram(s, PT_REQUEST_TEXT, "C");
                else expectProgram(s, PT_REQUEST_ABSENT);
                pt_surface_destroy(&s);
            }
        }
    }
}

static void programClipboardOrdering()
{
    auto s = openProgramClipboard();
    size_t length;
    uint32_t value;
    auto probe = [&] {
        assert(pt_surface_take_request(s, PT_REQUEST_PROGRAM_WRITE, nullptr, 0, &length, &value) == PT_BUFFER_TOO_SMALL);
        return length;
    };
    assert(write(s, "user\x1b]52;;QUFB\a") == PT_OK && probe() == 3);
    assert(write(s, "\x1b]52;c;\a") == PT_OK && !probe());
    expectProgram(s, PT_REQUEST_CLEAR);
    pt_changed_flags flags;
    uint8_t bytes[4];
    auto copy = [&](size_t cap) { return pt_surface_copy_selection(s, 0, bytes, cap, &length, &flags); };
    assert(write(s, "\x1b]52;;QQ==\a") == PT_OK);
    assert(copy(4) == PT_OK && !length);
    selectCells(s, {0, 0}, {3, 0});
    assert(copy(3) == PT_BUFFER_TOO_SMALL && length == 4 && probe() == 1);
    assert(copy(4) == PT_OK && length == 4);
    expectProgram(s, PT_REQUEST_ABSENT);
    assert(write(s, "\x1b]52;;QQ==\a") == PT_OK);
    auto result = pointer(s, {.action = PT_POINTER_BEGIN, .flags = PT_POINTER_FLAG_ALLOW_COPY, .buttons = PT_BUTTON_RIGHT});
    assert(result.effects & PT_POINTER_COPY);
    expectProgram(s, PT_REQUEST_ABSENT);
    assert(write(s, "\x1b]52;;Qg==\a\x1b]52;;Qw==\a") == PT_OK);
    assert(pt_surface_take_request(s, PT_REQUEST_POINTER_COPY, bytes, 4, &length, &value) == PT_OK && length == 4);
    expectProgram(s, PT_REQUEST_TEXT, "C");
    pt_surface_destroy(&s);
}

static void copySelection()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 6, 4, 10, 20, &flags) == PT_OK);
    assert(write(s, "abcde界xy\r\n\x1b]8;;https://example.org\aLabel\x1b]8;;\a") == PT_OK);
    selectCells(s, {0, 0}, {5, 2});
    const std::string expected = "abcde界xy\nLabel";
    size_t length;
    uint8_t bytes[64];
    auto copy = [&](bool clear, size_t cap) {
        return pt_surface_copy_selection(s, clear, cap ? bytes : nullptr, cap, &length, &flags);
    };
    auto before = stateOf(s).revision;
    assert(copy(true, 0) == PT_BUFFER_TOO_SMALL && length == expected.size() && !flags);
    assert(copy(true, length - 1) == PT_BUFFER_TOO_SMALL && length == expected.size() && !flags);
    assert(copy(false, length) == PT_OK && !flags && stateOf(s).revision == before);
    assert(std::string_view(reinterpret_cast<char*>(bytes), length) == expected);
    assert(copy(true, 0) == PT_BUFFER_TOO_SMALL && !flags);
    selectCells(s, {0, 0}, {2, 1}, true); // A direct retry sees the new selection.
    assert(copy(true, sizeof bytes) == PT_OK && !stateOf(s).has_selection);
    assert(flags == (PT_CHANGED_SELECTION | PT_CHANGED_STATE | PT_CHANGED_FRAME));
    assert(std::string_view(reinterpret_cast<char*>(bytes), length) == "abc\n界x");
    selectCells(s, {0, 3}, {4, 3});
    assert(copy(true, 0) == PT_OK && !length && !flags && stateOf(s).has_selection);
    pt_surface_destroy(&s);
}

static void pointerClipboard()
{
    auto s = openSurface();
    assert(write(s, "one two") == PT_OK);
    selectCells(s, {0, 0}, {2, 0});
    constexpr auto both = PT_POINTER_FLAG_ALLOW_COPY | PT_POINTER_FLAG_ALLOW_PASTE;
    auto right = [&](uint8_t flags) {
        auto result = pointer(s, {.action = PT_POINTER_BEGIN, .flags = flags, .buttons = PT_BUTTON_RIGHT});
        assert(!result.byte_count && !result.copies);
        return result;
    };
    assert(!right(PT_POINTER_FLAG_ALLOW_PASTE).effects && selected(s) == "one");
    auto copied = right(both);
    assert(copied.effects == (PT_POINTER_HANDLED | PT_POINTER_COPY) && (copied.changed & PT_CHANGED_SELECTION));
    assert(!stateOf(s).has_selection);
    size_t length;
    uint32_t value;
    uint8_t bytes[3];
    auto take = [&](size_t cap) {
        return pt_surface_take_request(s, PT_REQUEST_POINTER_COPY, cap ? bytes : nullptr, cap, &length, &value);
    };
    assert(take(0) == PT_BUFFER_TOO_SMALL && length == 3);
    selectCells(s, {4, 0}, {6, 0});
    assert(take(2) == PT_BUFFER_TOO_SMALL && length == 3 && selected(s) == "two");
    assert(take(3) == PT_OK && value == PT_REQUEST_TEXT && length == 3 && !memcmp(bytes, "one", 3));
    assert(take(0) == PT_OK && value == PT_REQUEST_ABSENT && !length);
    assert(right(both | PT_POINTER_FLAG_COPY_ON_SELECTION).effects == (PT_POINTER_HANDLED | PT_POINTER_PASTE));
    assert(!stateOf(s).has_selection);
    selectCells(s, {1, 1}, {3, 1});
    assert(!right(PT_POINTER_FLAG_ALLOW_COPY).effects && stateOf(s).has_selection);
    assert(right(both).effects == (PT_POINTER_HANDLED | PT_POINTER_PASTE) && !stateOf(s).has_selection);
    assert(take(0) == PT_OK && value == PT_REQUEST_ABSENT);
    selectCells(s, {0, 0}, {2, 0});
    assert(right(both).effects & PT_POINTER_COPY);
    assert(take(0) == PT_BUFFER_TOO_SMALL);
    pt_changed_flags changed;
    assert(pt_surface_reset(s, &changed) == PT_OK);
    assert(take(0) == PT_OK && value == PT_REQUEST_ABSENT && !length);
    pt_surface_destroy(&s);
}

static void linearSelection()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 6, 4, 10, 20, &flags) == PT_OK);
    assert(write(s, "abcdefghi  \r\njkl") == PT_OK && selected(s).empty());
    auto press = pointer(s, {.x_px = 1, .y_px = 10, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    assert(press.effects == (PT_POINTER_HANDLED | PT_POINTER_CAPTURE) && !press.changed);
    auto move = pointer(s, {.x_px = 29, .y_px = 50, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(move.changed == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_SELECTION));
    assert(selected(s) == "abcdefghi\njkl" && rowText(s, 0) == "abcdef" && rowText(s, 1) == "ghi");
    auto before = stateOf(s);
    assert(!pointer(s, {.x_px = 27.5, .y_px = 51, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT}).changed);
    auto release = pointer(s, {.x_px = 29, .y_px = 50, .action = PT_POINTER_UPDATE});
    assert(release.effects == PT_POINTER_HANDLED && !release.changed && stateOf(s).revision == before.revision);
    assert(selected(s) == "abcdefghi\njkl");
    assert(pointer(s, {.x_px = 29, .y_px = 50, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT}).changed & PT_CHANGED_SELECTION);
    assert(!stateOf(s).has_selection && selected(s).empty());
    pointer(s, {.x_px = -10, .y_px = -12, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(selected(s) == "abcdefghi\njkl");
    pointer(s, {.action = PT_POINTER_CANCEL});
    assert(selected(s) == "abcdefghi\njkl");
    assert(pt_surface_clear_selection(s, &flags) == PT_OK && (flags & PT_CHANGED_SELECTION));
    assert(selected(s).empty() && !stateOf(s).has_selection);
    assert(pt_surface_clear_selection(s, &flags) == PT_OK && !flags);
    pt_surface_destroy(&s);
}

static void repeatClicks()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 8, 4, 10, 20, &flags) == PT_OK);
    assert(write(s, "abc longword xyz\r\nnext row") == PT_OK);
    auto press = [&](uint64_t time, double x = 52, double y = 10) {
        return pointer(s, {.x_px = x, .y_px = y, .time_ns = time, .repeat_interval_ns = 500,
            .action = PT_POINTER_BEGIN, .repeat_width_px = 10, .repeat_height_px = 4, .buttons = PT_BUTTON_LEFT});
    };
    auto up = [&] { pointer(s, {.x_px = 52, .y_px = 10, .action = PT_POINTER_UPDATE}); };
    press(10);
    up();
    press(20, 52, 13); // Within the enclosing circle, outside the Windows rectangle.
    assert(selected(s).empty());
    up();
    press(30, 57, 11);
    assert(selected(s) == "longword");
    up();
    press(40, 52, 13);
    assert(selected(s) == "abc longword xyz");
    pointer(s, {.x_px = 22, .y_px = 51, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(selected(s) == "abc longword xyz\nnext row");
    up();
    for (auto time : {1000, 1600, 1599, 0, 0, 1700}) {
        press(time);
        assert(selected(s).empty());
        up();
    }
    press(1800);
    pointer(s, {.x_px = 62, .y_px = 30, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(selected(s) == "longword xyz");
    pt_surface_destroy(&s);
}

static void rectangles()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 6, 4, 10, 20, &flags) == PT_OK);
    assert(write(s, "abcdefghijklmno   ") == PT_OK);
    for (bool left : {true, false}) for (bool down : {true, false}) {
        pointer(s, {.x_px = left ? 11. : 39., .y_px = down ? 10. : 50., .action = PT_POINTER_BEGIN, .mods = PT_ALT, .buttons = PT_BUTTON_LEFT});
        pointer(s, {.x_px = left ? 39. : 11., .y_px = down ? 50. : 10., .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
        pointer(s, {.action = PT_POINTER_UPDATE});
        assert(selected(s) == "bcd\nhij\nno" && rowText(s, 1) == "ghijkl");
    }
    assert(pt_surface_reset(s, &flags) == PT_OK && write(s, "a界b\r\nc広d") == PT_OK);
    for (double x : {11., 21.}) { // Start on either physical cell of the wide owner.
        pointer(s, {.x_px = x, .y_px = 10, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
        pointer(s, {.x_px = 29, .y_px = 10, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
        assert(selected(s) == "界");
        pointer(s, {.x_px = x, .y_px = 10, .action = PT_POINTER_BEGIN, .mods = PT_ALT, .buttons = PT_BUTTON_LEFT});
        pointer(s, {.x_px = 29, .y_px = 30, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
        assert(selected(s) == "界\n広");
    }
    pt_surface_destroy(&s);
}

static void pressGuards()
{
    auto s = openSurface();
    auto initial = stateOf(s);
    auto w = initial.cell_width_px, h = initial.cell_height_px;
    pt_viewport vp{10 * w + 1, 4 * h + 1, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(write(s, "first\r\nsecond\r\nthird\r\nfourth\r\nfifth") == PT_OK);
    auto shown = stateOf(s);
    assert(shown.mapping_epoch != initial.mapping_epoch);
    pt_pointer_event press{.x_px = 0, .y_px = 0, .presented_scroll_offset = shown.scroll_offset,
        .action = PT_POINTER_BEGIN, .mapping_epoch = shown.mapping_epoch, .flags = PT_POINTER_FLAG_CHECK_SCROLL_OFFSET, .buttons = PT_BUTTON_LEFT};
    auto reject = [&](double x, double y) {
        auto event = press;
        event.x_px = x;
        event.y_px = y;
        auto before = stateOf(s);
        auto result = pointer(s, event);
        assert(!result.effects && !result.changed && stateOf(s).revision == before.revision);
        assert(stateOf(s).has_selection == before.has_selection);
    };
    assert(write(s, "!") == PT_OK && pointer(s, press).effects & PT_POINTER_CAPTURE);
    pointer(s, {.x_px = 1e4, .y_px = 1e4, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    pointer(s, {.action = PT_POINTER_UPDATE});
    assert(selected(s) == "second\nthird\nfourth\nfifth!");
    reject(-0.01, 0);
    reject(0, -0.01);
    reject(10. * w, 0);
    reject(0, 4. * h);
    assert(write(s, "\x1b[?2026h") == PT_OK);
    reject(0, 0);
    assert(write(s, "\x1b[?2026l") == PT_OK);
    wheel(s, 120);
    reject(0, 0);
    press.presented_scroll_offset = 0;
    assert(write(s, "\r\nsixth") == PT_OK && stateOf(s).mapping_epoch == shown.mapping_epoch);
    assert(pointer(s, press).effects & PT_POINTER_CAPTURE);
    pointer(s, {.x_px = 5. * w - 0.01, .y_px = 0, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(selected(s) == "first"); // VIEWPORT, not ACTIVE.
    reject(-1, 0);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).effects && selected(s) == "first");
    assert(pointer(s, press).effects & PT_POINTER_CAPTURE);
    vp.width_px++;
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).effects && stateOf(s).mapping_epoch != shown.mapping_epoch);
    reject(0, 0);
    press.mapping_epoch = stateOf(s).mapping_epoch;
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(pointer(s, press).effects & PT_POINTER_CAPTURE);
    assert(write(s, "\x1b[?1049h") == PT_OK && stateOf(s).mapping_epoch != press.mapping_epoch);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).effects);
    pt_changed_flags flags;
    auto alt = stateOf(s);
    assert(pt_surface_reset(s, &flags) == PT_OK && stateOf(s).mapping_epoch != alt.mapping_epoch);
    auto primary = stateOf(s);
    assert(write(s, "\x1b" "cNEW") == PT_OK && stateOf(s).mapping_epoch != primary.mapping_epoch);
    press = {.action = PT_POINTER_BEGIN, .mapping_epoch = primary.mapping_epoch, .buttons = PT_BUTTON_LEFT};
    reject(0, 0);
    press.mapping_epoch = 0;
    assert(pointer(s, press).effects & PT_POINTER_CAPTURE);
    auto epoch = stateOf(s).mapping_epoch;
    assert(write(s, "\x1b[?1049hALT\x1b[?1049l") == PT_OK);
    assert(stateOf(s).mapping_epoch != epoch && !pointer(s, {.action = PT_POINTER_SYNC}).effects);
    assert(pt_surface_resize(s, 5, 5, 0, 12, &flags) == PT_OK);
    reject(0, 0);
    assert(pt_surface_resize(s, 5, 5, 12, 0, &flags) == PT_OK);
    reject(0, 0);
    pt_surface_destroy(&s);
}

static pt_surface* dragHistory()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 8, 4, 10, 20, &flags) == PT_OK);
    assert(write(s, "0\r\n1\r\n2\r\n3\r\n4\r\n5") == PT_OK);
    return s;
}

static void wheelBeforeDrag()
{
    auto s = dragHistory();
    pointer(s, {.x_px = 1, .y_px = 79, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    auto result = wheel(s, 120);
    assert(stateOf(s).scroll_offset == 1 && !stateOf(s).has_selection);
    assert(result.effects == (PT_POINTER_CAPTURE | PT_POINTER_HANDLED));
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).autoscroll_interval_ms);
    // A stale tick for a different band must not turn that press into a drag either.
    assert(!pointer(s, {.x_px = 19, .y_px = 0, .action = PT_POINTER_AUTOSCROLL_TICK}).changed);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).autoscroll_interval_ms);
    pt_surface_destroy(&s);
}

static void wheelDuringDrag()
{
    auto s = dragHistory();
    pointer(s, {.x_px = 1, .y_px = 10, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    pointer(s, {.x_px = 9, .y_px = 70, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(selected(s) == "2\n3\n4\n5");
    auto before = stateOf(s);
    auto result = wheel(s, 120);
    assert(result.effects == (PT_POINTER_CAPTURE | PT_POINTER_HANDLED));
    assert(result.changed == (PT_CHANGED_SCROLLBAR | PT_CHANGED_SELECTION | PT_CHANGED_FRAME | PT_CHANGED_STATE));
    assert(stateOf(s).revision == before.revision + 1 && selected(s) == "2\n3\n4");
    pt_surface_destroy(&s);
}

static void onePixelPanel()
{
    auto s = openSurface();
    pt_viewport vp{120, 1, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(write(s, "one\r\ntwo\r\nthree") == PT_OK);
    pt_changed_flags flags;
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK && !stateOf(s).scroll_offset);
    pointer(s, {.x_px = 1, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    assert(pointer(s, {.x_px = 19, .y_px = .75, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT}).autoscroll_interval_ms);
    pointer(s, {.x_px = 19, .y_px = 1, .action = PT_POINTER_AUTOSCROLL_TICK});
    assert(stateOf(s).scroll_offset == 1 && rowText(s, 0) == "two");
    pt_surface_destroy(&s);
}

static void dragAutoscroll()
{
    uint32_t expectedEdge{}, expectedOutside{}, expectedCap{};
    for (float scale : {1.f, 1.25f, 1.5f, 2.f}) for (bool partial : {false, true}) {
        auto s = openSurface();
        pt_viewport vp{400, 300, 1, scale};
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        auto ch = stateOf(s).cell_height_px;
        vp.height_px = ch * 6 + (partial ? ch - 1 : 0);
        assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
        assert(write(s, numberedHistory()) == PT_OK);
        auto bottom = stateOf(s).scroll_offset;
        pt_changed_flags flags;
        assert(pt_surface_scroll_by(s, -2, &flags) == PT_OK);
        const double edge = vp.height_px - 1.;
        auto drag = [&](double y, uint32_t action = PT_POINTER_UPDATE, uint8_t buttons = PT_BUTTON_LEFT) {
            return pointer(s, {.x_px = 75, .y_px = y, .action = action, .buttons = buttons});
        };
        pointer(s, {.x_px = 1, .y_px = 2. * ch, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
        auto inside = drag(edge - scale);
        auto interval = drag(edge).autoscroll_interval_ms;
        assert(inside.autoscroll_interval_ms == interval && interval > 0 && interval <= 250);
        assert(pointer(s, {.action = PT_POINTER_SYNC}).autoscroll_interval_ms == interval);
        auto before = stateOf(s);
        auto discard = pointer(s, {.action = PT_POINTER_DISCARD_FRAME});
        assert(discard.effects == (PT_POINTER_CAPTURE | PT_POINTER_AUTOSCROLL) && !discard.changed);
        assert(discard.autoscroll_interval_ms == interval && discard.mapping_epoch == before.mapping_epoch);
        auto tick = drag(edge, PT_POINTER_AUTOSCROLL_TICK, 0);
        assert((tick.changed & PT_CHANGED_SCROLLBAR) && (tick.changed & PT_CHANGED_SELECTION));
        assert(stateOf(s).revision == before.revision + 1 && stateOf(s).scroll_offset == bottom - 1);
        auto outside = drag(vp.height_px + 16. * scale).autoscroll_interval_ms;
        auto cap = drag(vp.height_px + 1000. * scale).autoscroll_interval_ms;
        assert(interval > outside && outside > cap && cap && cap == drag(1e6).autoscroll_interval_ms);
        if (expectedEdge) assert(interval == expectedEdge && outside == expectedOutside && cap == expectedCap);
        expectedEdge = interval;
        expectedOutside = outside;
        expectedCap = cap;
        auto reentry = drag(edge / 2, PT_POINTER_AUTOSCROLL_TICK, 0);
        assert(!reentry.autoscroll_interval_ms && stateOf(s).scroll_offset == bottom - 1);
        assert(drag(0).autoscroll_interval_ms && !drag(edge / 2).autoscroll_interval_ms);
        assert(!drag(edge / 2, PT_POINTER_AUTOSCROLL_TICK, 0).changed);
        assert(drag(edge).autoscroll_interval_ms);
        assert(!drag(edge, PT_POINTER_AUTOSCROLL_TICK, 0).autoscroll_interval_ms && stateOf(s).viewport_active);
        assert(drag(1.5 * scale).autoscroll_interval_ms == interval);
        assert(drag(-16. * scale).autoscroll_interval_ms == outside);
        assert(drag(0, PT_POINTER_AUTOSCROLL_TICK, 0).autoscroll_interval_ms && stateOf(s).scroll_offset == bottom - 1);
        assert(!drag(0, PT_POINTER_UPDATE, 0).autoscroll_interval_ms);
        assert(!drag(0, PT_POINTER_AUTOSCROLL_TICK, 0).changed);
        pt_surface_destroy(&s);
    }
}

static void wheelLimits()
{
    auto s = dragHistory();
    // Use a tick to restore room without explicitly repositioning or reversing the wheel.
    assert(wheel(s, 300).changed && !stateOf(s).scroll_offset);
    pointer(s, {.x_px = 1, .y_px = 40, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    auto tick = [&](double y) {
        pointer(s, {.x_px = 19, .y_px = y, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
        pointer(s, {.x_px = 19, .y_px = y, .action = PT_POINTER_AUTOSCROLL_TICK});
    };
    tick(79);
    assert(stateOf(s).scroll_offset == 1 && !wheel(s, 60).changed);
    // Hitting a limit by autoscroll also discards the outward half-row.
    tick(0);
    assert(!stateOf(s).scroll_offset);
    tick(79);
    assert(stateOf(s).scroll_offset == 1 && !wheel(s, 60).changed);
    assert(wheel(s, -180).changed && stateOf(s).viewport_active);
    tick(0);
    assert(stateOf(s).scroll_offset == 1 && !wheel(s, -60).changed);
    tick(79);
    assert(stateOf(s).viewport_active);
    tick(0);
    assert(stateOf(s).scroll_offset == 1 && !wheel(s, -60).changed);
    pt_surface_destroy(&s);
}

static void tickAfterScrollLimit()
{
    auto s = dragHistory();
    pt_changed_flags flags;
    pointer(s, {.x_px = 1, .y_px = 30, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    pointer(s, {.x_px = 19, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    auto tick = [&](double y) {
        return pointer(s, {.x_px = 19, .y_px = y, .action = PT_POINTER_AUTOSCROLL_TICK});
    };
    assert(tick(0).autoscroll_interval_ms && !tick(0).autoscroll_interval_ms && !stateOf(s).scroll_offset);
    assert(!tick(40).autoscroll_interval_ms);
    assert(pt_surface_scroll_by(s, 1, &flags) == PT_OK && stateOf(s).scroll_offset == 1);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).autoscroll_interval_ms);

    pointer(s, {.x_px = 19, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(!tick(0).autoscroll_interval_ms && !stateOf(s).scroll_offset);
    assert(tick(79).autoscroll_interval_ms && !stateOf(s).scroll_offset);
    assert(tick(79).changed & PT_CHANGED_SCROLLBAR);
    assert(stateOf(s).scroll_offset == 1);
    pt_surface_destroy(&s);
}

static void autoscrollReconciliation()
{
    auto s = dragHistory();
    pt_changed_flags flags;
    pointer(s, {.x_px = 11, .y_px = 30, .action = PT_POINTER_BEGIN, .mods = PT_ALT, .buttons = PT_BUTTON_LEFT});
    auto move = pointer(s, {.x_px = 11, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    assert(move.autoscroll_interval_ms && !move.changed && !stateOf(s).has_selection);
    auto before = stateOf(s);
    pt_pointer_event tick{.x_px = 11, .action = PT_POINTER_AUTOSCROLL_TICK};
    auto first = pointer(s, tick);
    assert(first.changed == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_SCROLLBAR));
    assert(stateOf(s).revision == before.revision + 1 && stateOf(s).scroll_offset == 1);
    assert(!pointer(s, tick).autoscroll_interval_ms && stateOf(s).scroll_offset == 0);
    assert(!pointer(s, tick).changed);
    assert(pt_surface_scroll_by(s, 1, &flags) == PT_OK);
    assert(pointer(s, {.action = PT_POINTER_SYNC}).autoscroll_interval_ms);
    assert(!pointer(s, {.action = PT_POINTER_CANCEL}).effects && !pointer(s, tick).changed);
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK);
    pointer(s, {.x_px = 1, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    assert(pointer(s, {.x_px = 35, .y_px = 79, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT}).autoscroll_interval_ms);
    pt_appearance limited{.scrollback_rows = 100};
    assert(pt_surface_set_appearance(s, &limited, nullptr) == PT_OK);
    assert(stateOf(s).mapping_epoch == before.mapping_epoch);
    assert(write(s, numberedHistory(), nullptr, nullptr, 0, &flags) == PT_OK);
    assert((flags & PT_CHANGED_STATE) && stateOf(s).mapping_epoch != before.mapping_epoch);
    assert(!pointer(s, {.action = PT_POINTER_SYNC}).effects && !pointer(s, tick).changed);
    pt_surface_destroy(&s);
}

static pt_surface* mouseSurface(std::string_view vt)
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 120, 120, 8, 16, &flags) == PT_OK);
    assert(write(s, vt) == PT_OK);
    return s;
}

static pt_pointer_result mouse(pt_surface* s, uint32_t action, uint8_t buttons, double x, double y, uint16_t mods = 0)
{
    return pointer(s, {.x_px = x, .y_px = y, .action = action, .mods = mods,
        .flags = PT_POINTER_FLAG_ALLOW_REPORT, .buttons = buttons});
}

static void packet(const pt_pointer_result& result, std::string_view expected, uint32_t effects = PT_POINTER_HANDLED,
    uint16_t copies = 1)
{
    std::string_view actual(reinterpret_cast<const char*>(result.bytes), result.byte_count);
    if (actual != expected) std::fprintf(stderr, "Expected [%.*s], got [%.*s]\n", int(expected.size()), expected.data(),
        int(actual.size()), actual.data());
    assert(actual == expected && result.effects == effects);
    assert(result.copies == (expected.empty() ? 0 : copies));
}

static constexpr auto captured = PT_POINTER_HANDLED | PT_POINTER_CAPTURE;

static void mouseModes()
{
    // The first report in each row is Ctrl+Left under ?9h, which strips Ctrl.
    struct Format { const char* enable; std::string_view x10, press, drag, release, hover, edge; };
    constexpr Format formats[]{
        {"", "\x1b[M !\"", "\x1b[M0!\"", "\x1b[M@\"\"", "\x1b[M#\"\"", "\x1b[MC!\"", ""},
        {"\x1b[?1005h", "\x1b[M !\"", "\x1b[M0!\"", "\x1b[M@\"\"", "\x1b[M#\"\"", "\x1b[MC!\"", "\x1b[M \xc2\x80!"},
        {"\x1b[?1006h", "\x1b[<0;1;2M", "\x1b[<16;1;2M", "\x1b[<32;2;2M", "\x1b[<0;2;2m", "\x1b[<35;1;2M", "\x1b[<0;96;1M"},
        {"\x1b[?1015h", "\x1b[32;1;2M", "\x1b[48;1;2M", "\x1b[64;2;2M", "\x1b[35;2;2M", "\x1b[67;1;2M", "\x1b[32;96;1M"},
        {"\x1b[?1016h", "\x1b[<0;4;24M", "\x1b[<16;4;24M", "\x1b[<32;12;24M", "\x1b[<0;12;24m", "\x1b[<35;4;24M", "\x1b[<0;764;8M"},
    };
    for (int tracking : {0, 9, 1000, 1002, 1003}) for (auto& format : formats) {
        auto s = mouseSurface("abcd\r\nefgh");
        if (tracking) assert(write(s, "\x1b[?" + std::to_string(tracking) + "h") == PT_OK);
        assert(write(s, format.enable) == PT_OK);
        auto press = mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 4, 24, PT_CTRL);
        packet(press, tracking == 0 ? "" : tracking == 9 ? format.x10 : format.press, captured);
        assert(!press.changed);
        auto drag = mouse(s, PT_POINTER_UPDATE, PT_BUTTON_LEFT, 12, 24);
        packet(drag, tracking >= 1002 ? format.drag : "", captured);
        packet(mouse(s, PT_POINTER_UPDATE, 0, 12, 24), tracking >= 1000 ? format.release : "");
        assert(stateOf(s).has_selection == (tracking == 0));
        auto hover = mouse(s, PT_POINTER_HOVER, 0, 4, 24);
        packet(hover, tracking == 1003 ? format.hover : "", tracking == 1003 ? PT_POINTER_HANDLED : 0);
        if (tracking) {
            auto edge = mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 764, 8);
            packet(edge, format.edge, format.edge.empty() ? PT_POINTER_HANDLED : captured);
        }
        pt_surface_destroy(&s);
    }
}

static void mouseChords()
{
    auto s = mouseSurface("\x1b[?1003;1006h");
    constexpr uint8_t left = PT_BUTTON_LEFT, right = PT_BUTTON_RIGHT, middle = PT_BUTTON_MIDDLE;
    constexpr uint8_t extra = PT_BUTTON_X1 | PT_BUTTON_X2;
    packet(mouse(s, PT_POINTER_UPDATE, left, 4, 8), "", 0);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 4, 8), "", 0); // An orphan release isn't hover.
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[<0;1;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | right, 4, 8, PT_SHIFT), "\x1b[<6;1;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | right, 12, 8, PT_SHIFT), "\x1b[<38;2;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 12, 8), "\x1b[<2;2;1m", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 20, 8), "\x1b[<32;3;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | middle | right, 20, 8), "\x1b[<1;3;1M\x1b[<2;3;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, extra, 20, 8),
        "\x1b[<0;3;1m\x1b[<1;3;1m\x1b[<2;3;1m\x1b[<128;3;1M\x1b[<129;3;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, extra, 28, 8), "\x1b[<161;4;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 28, 8, PT_SHIFT), "\x1b[<132;4;1m\x1b[<133;4;1m");
    packet(mouse(s, PT_POINTER_BEGIN, right, 4, 8, PT_ALT), "\x1b[<10;1;1M", captured);
    packet(pointer(s, {.action = PT_POINTER_EXIT}), "", PT_POINTER_CAPTURE);
    packet(mouse(s, PT_POINTER_UPDATE, right, 5, 9), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, right, -20, 50), "\x1b[<34;1;4M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1500, 2100), "\x1b[<2;120;120m");
    pt_surface_destroy(&s);
}

static void legacyMouse()
{
    auto s = mouseSurface("abcd\x1b[?1003h");
    selectCells(s, {0, 0}, {2, 0});
    auto before = stateOf(s);
    constexpr auto left = PT_BUTTON_LEFT;
    constexpr double x = 759.99999, y = 1519.99999;
    packet(mouse(s, PT_POINTER_BEGIN, left, 760, 8), "");
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 1520), "");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_X1, 4, 8), "");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_X2, 4, 8), "");
    packet(mouse(s, PT_POINTER_HOVER, 0, 764, 8), "");
    packet(mouse(s, PT_POINTER_HOVER, 0, x, 8), "\x1b[MC\x7f!");
    packet(mouse(s, PT_POINTER_HOVER, 0, 4, y), "\x1b[MC!\x7f");
    assert(stateOf(s).revision == before.revision && selected(s) == "abc");
    auto press = mouse(s, PT_POINTER_BEGIN, left, x, y);
    packet(press, "\x1b[M \x7f\x7f", captured);
    assert(press.changed == (PT_CHANGED_STATE | PT_CHANGED_SELECTION | PT_CHANGED_FRAME) && selected(s).empty());
    packet(mouse(s, PT_POINTER_UPDATE, left, -10, y), "\x1b[M@!\x7f", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, x, -1), "\x1b[M@\x7f!", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, x, y, PT_SHIFT), "\x1b[MD\x7f\x7f", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 760, y), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | PT_BUTTON_RIGHT, x, 1520), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, PT_BUTTON_RIGHT, 764, 8, PT_SHIFT), "\x1b[M'\x7f\x7f", captured);
    packet(mouse(s, PT_POINTER_UPDATE, PT_BUTTON_RIGHT, 4, 8), "", captured); // No phantom 1003 hover.
    packet(mouse(s, PT_POINTER_UPDATE, 0, 4, 8), ""); // Never release a filtered press.
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[M !!", captured);
    // Even a filtered transition moves the last safe position for the held Left.
    packet(mouse(s, PT_POINTER_UPDATE, left | PT_BUTTON_X1, 156, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 764, 8), "\x1b[M#4!");
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[M !!", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | PT_BUTTON_X2, 764, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, x, y), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 764, 8), "\x1b[M#\x7f\x7f");
    pt_changed_flags changed;
    assert(pt_surface_resize(s, 80, 24, 8, 16, &changed) == PT_OK);
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[M !!", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1500, 2100), "\x1b[M#p8"); // Clamp before testing 95.
    pt_surface_destroy(&s);
}

static void mouseInvalidation()
{
    auto measured = openSurface();
    assert(write(measured, "\x1b[?1003;1006h") == PT_OK);
    auto epoch = stateOf(measured).mapping_epoch;
    packet(mouse(measured, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 0, 0), "\x1b[<0;1;1M", captured);
    // A font change invalidates hit testing even if both faces round to the same cell box.
    pt_appearance font{.font_weight = 401};
    assert(pt_surface_set_appearance(measured, &font, nullptr) == PT_OK);
    assert(stateOf(measured).mapping_epoch != epoch);
    packet(pointer(measured, {.action = PT_POINTER_SYNC}), "", 0);
    pt_surface_destroy(&measured);

    auto s = mouseSurface("abc\x1b[?1003;1006h");
    constexpr auto left = PT_BUTTON_LEFT;
    auto hover = [&] { return mouse(s, PT_POINTER_HOVER, 0, 4, 8); };
    packet(hover(), "\x1b[<35;1;1M");
    assert(write(s, "?\x1b[?1003h") == PT_OK);
    packet(mouse(s, PT_POINTER_HOVER, 0, 6, 10), "");
    packet(pointer(s, {.action = PT_POINTER_EXIT}), "", 0);
    packet(hover(), "\x1b[<35;1;1M");
    assert(write(s, "\x1b[?1002h\x1b[?1003h") == PT_OK);
    packet(hover(), "\x1b[<35;1;1M"); // The intermediate tracking change resets deduplication.
    assert(write(s, "\x1b[?1016h") == PT_OK);
    packet(hover(), "\x1b[<35;4;8M");
    packet(hover(), "\x1b[<35;4;8M");
    assert(write(s, "\x1b[?1016l") == PT_OK);
    packet(hover(), "\x1b[MC!!"); // 1006 still set, effective format now legacy.
    assert(write(s, "\x1b[?1000l") == PT_OK);
    packet(hover(), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, left, 1, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 22, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 22, 8), "");
    assert(selected(s) == "abc"); // Misleading tracking bits must not defeat local selection.

    for (auto change : {"\x1b[?1000l", "\x1b[?1002h", "\x1b[?1005h", "\x1b[?1016h\x1b[?1006h",
                        "\x1b[?1003l\x1b[?1003h", "\x1b[?1049h\x1b[?1049l", "\x1b" "c"}) {
        assert(write(s, "\x1b[?1003;1006h") == PT_OK);
        packet(mouse(s, PT_POINTER_BEGIN, left, 1, 8), "\x1b[<0;1;1M", captured);
        assert(write(s, change) == PT_OK);
        packet(pointer(s, {.action = PT_POINTER_SYNC}), "", 0);
        packet(mouse(s, PT_POINTER_UPDATE, left, 22, 8), "", 0);
        packet(mouse(s, PT_POINTER_UPDATE, 0, 22, 8), "", 0);
    }
    assert(write(s, "\x1b[?1003;1006h") == PT_OK);
    for (uint32_t action : {PT_POINTER_BEGIN, PT_POINTER_HOVER}) {
        pt_pointer_event e{.action = action, .flags = PT_POINTER_FLAG_ALLOW_REPORT};
        if (action == PT_POINTER_BEGIN) e.buttons = left;
        e.mapping_epoch = stateOf(s).mapping_epoch + 1;
        packet(pointer(s, e), "", 0);
        e.mapping_epoch = 0;
        e.flags |= PT_POINTER_FLAG_CHECK_SCROLL_OFFSET;
        e.presented_scroll_offset = 1;
        packet(pointer(s, e), "", 0);
        e.presented_scroll_offset = 0;
        e.x_px = 960;
        packet(pointer(s, e), "", 0);
        e.x_px = 0;
        assert(write(s, "\x1b[?2026h") == PT_OK);
        packet(pointer(s, e), "", 0);
        assert(write(s, "\x1b[?2026l") == PT_OK);
    }
    pt_changed_flags changed;
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[<0;1;1M", captured);
    packet(pointer(s, {.action = PT_POINTER_CANCEL}), "", 0);
    packet(hover(), "\x1b[<35;1;1M");
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[<0;1;1M", captured);
    assert(pt_surface_resize(s, 80, 24, 8, 16, &changed) == PT_OK);
    packet(pointer(s, {.action = PT_POINTER_SYNC}), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[<0;1;1M", captured);
    assert(pt_surface_reset(s, &changed) == PT_OK);
    packet(pointer(s, {.action = PT_POINTER_SYNC}), "", 0);
    pt_surface_destroy(&s);
}

static void mouseOwnership()
{
    constexpr auto left = PT_BUTTON_LEFT;
    auto s = mouseSurface("abcd\r\nefgh\x1b[?1003;1006h\x1b[>1s");
    packet(mouse(s, PT_POINTER_HOVER, 0, 4, 8, PT_SHIFT), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_RIGHT, 4, 8, PT_SHIFT), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, left, 1, 8, PT_SHIFT | PT_ALT), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left | PT_BUTTON_RIGHT, 14, 24), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, PT_BUTTON_RIGHT, 14, 24), "");
    assert(selected(s) == "ab\nef");
    packet(mouse(s, PT_POINTER_HOVER, 0, 4, 8), "\x1b[<35;1;1M");
    assert(selected(s) == "ab\nef");
    assert(write(s, "\x1b[?9h") == PT_OK);
    for (auto button : {PT_BUTTON_X1, PT_BUTTON_X2}) {
        auto suppressed = mouse(s, PT_POINTER_BEGIN, uint8_t(button), 4, 8);
        packet(suppressed, "");
        assert(!suppressed.changed && selected(s) == "ab\nef");
    }
    auto click = [&](uint64_t time) {
        auto result = pointer(s, {.x_px = 4, .y_px = 8, .time_ns = time, .repeat_interval_ns = 500,
            .action = PT_POINTER_BEGIN, .repeat_width_px = 4, .repeat_height_px = 4, .mods = PT_SHIFT,
            .flags = PT_POINTER_FLAG_ALLOW_REPORT, .buttons = left});
        packet(result, "", captured);
        packet(mouse(s, PT_POINTER_UPDATE, 0, 4, 8), "");
    };
    click(10);
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_X1, 4, 8), "");
    click(20);
    assert(selected(s) == "abcd");
    auto accepted = mouse(s, PT_POINTER_BEGIN, PT_BUTTON_MIDDLE, 4, 8, PT_CTRL);
    packet(accepted, "\x1b[<1;1;1M", captured);
    assert(accepted.changed == (PT_CHANGED_SELECTION | PT_CHANGED_STATE | PT_CHANGED_FRAME));
    packet(mouse(s, PT_POINTER_UPDATE, PT_BUTTON_RIGHT, 4, 8), "\x1b[<2;1;1M", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 4, 8), "");
    click(30);
    assert(selected(s).empty()); // Only an accepted app BEGIN resets repeat history.
    packet(mouse(s, PT_POINTER_BEGIN, left, 4, 8), "\x1b[<0;1;1M", captured);
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    packet(pointer(s, {.action = PT_POINTER_SYNC}), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, left, 1, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 22, 8), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 22, 8), "");
    assert(selected(s) == "abc");
    pt_surface_destroy(&s);

    s = dragHistory();
    assert(write(s, "\x1b[?1003;1006h") == PT_OK);
    pt_changed_flags changed;
    packet(mouse(s, PT_POINTER_BEGIN, left, 1, 10), "\x1b[<0;1;1M", captured);
    assert(pt_surface_scroll_by(s, -1, &changed) == PT_OK);
    packet(pointer(s, {.action = PT_POINTER_SYNC}), "", 0);
    packet(mouse(s, PT_POINTER_HOVER, 0, 1, 10), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, left, 1, 10), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, left, 9, 30), "", captured);
    assert(selected(s) == "1\n2");
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    packet(mouse(s, PT_POINTER_UPDATE, left, 9, 50), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 9, 50), "");
    assert(selected(s) == "1\n2\n3");
    pt_surface_destroy(&s);
}

static pt_pointer_result turn(pt_surface* s, int32_t delta, uint16_t mods = 0, bool horizontal = false,
    double x = 4, double y = 8)
{
    auto flags = uint8_t(PT_POINTER_FLAG_ALLOW_REPORT | (horizontal ? PT_POINTER_FLAG_HORIZONTAL : 0));
    return pointer(s, {.x_px = x, .y_px = y, .action = PT_POINTER_WHEEL, .wheel_delta = delta,
        .wheel_lines = 1, .mods = mods, .flags = flags});
}

static void rejectPointer(pt_surface* s, pt_pointer_event event)
{
    pt_pointer_result result{1, 2, 3, 4, 5, 6};
    assert(pt_surface_pointer(s, &event, &result) == PT_INVALID_ARG);
    assert(!result.changed && !result.effects && !result.mapping_epoch && !result.autoscroll_interval_ms);
    assert(!result.byte_count && !result.copies);
}

static void rejectBurst(pt_surface* s, int32_t delta)
{
    rejectPointer(s, {.action = PT_POINTER_WHEEL, .wheel_delta = delta, .flags = PT_POINTER_FLAG_ALLOW_REPORT});
}

static void appWheel()
{
    auto s = mouseSurface("abc\x1b[?1003;1006h");
    selectCells(s, {0, 0}, {2, 0});
    packet(turn(s, 60), "");
    packet(turn(s, -60, 0, true), "");
    packet(turn(s, 60), "\x1b[<64;1;1M");
    packet(turn(s, -60, 0, true), "\x1b[<66;1;1M");
    packet(turn(s, -120, PT_CTRL), "\x1b[<81;1;1M");
    packet(turn(s, 240, 0, true), "\x1b[<67;1;1M", PT_POINTER_HANDLED, 2);
    packet(turn(s, 120, 0, false, 960), "", 0);
    packet(pointer(s, {.action = PT_POINTER_WHEEL, .wheel_delta = 240, .flags = PT_POINTER_FLAG_ALLOW_REPORT}),
        "\x1b[<64;1;1M", PT_POINTER_HANDLED, 2); // Windows lines disabled.
    packet(turn(s, 80), "");
    packet(turn(s, -80), "");
    packet(turn(s, -40), "\x1b[<65;1;1M");
    packet(turn(s, 80), "");
    packet(turn(s, 120, PT_SHIFT), "");
    packet(turn(s, 40), "");
    packet(turn(s, 120, PT_SHIFT, true), "", 0);
    assert(selected(s) == "abc");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 4, 8), "\x1b[<0;1;1M", captured);
    packet(turn(s, 80, PT_SHIFT | PT_CTRL), "\x1b[<84;1;1M", captured);
    packet(turn(s, 60), "", captured);
    rejectBurst(s, 512 * 120 + 60);
    rejectBurst(s, INT32_MIN);
    packet(turn(s, 60), "\x1b[<64;1;1M", captured);
    packet(turn(s, -512 * 120), "\x1b[<65;1;1M", captured, 512);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 4, 8), "\x1b[<0;1;1m");
    packet(turn(s, 80), "");
    assert(write(s, "\x1b[?1005h\x1b[?1006h") == PT_OK);
    packet(turn(s, 40), "");
    assert(write(s, "\x1b[?1006l") == PT_OK);
    packet(turn(s, 120, 0, false, 760), "");
    packet(turn(s, 120, 0, false, 759.99999, 1519.99999), "\x1b[M\x60\x7f\x7f");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 4, 8), "\x1b[M !!", captured);
    packet(turn(s, 120, PT_CTRL | PT_SHIFT | PT_ALT, true, 759.99999, 1519.99999), "\x1b[M\x7f\x7f\x7f", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 764, 8), "\x1b[M#\x7f\x7f");
    pt_surface_destroy(&s);
}

static void legacyWheelCarry()
{
    auto s = mouseSurface("\x1b[?1003h");
    packet(turn(s, 60, 0, false, 760), ""); // Column 96 cannot contribute to the next report.
    packet(turn(s, 60), "");
    packet(turn(s, 60, 0, false, 760), ""); // Nor can it consume the existing half-detent.
    rejectPointer(s, {.x_px = 760, .action = PT_POINTER_WHEEL, .wheel_delta = 512 * 120 + 60,
        .flags = PT_POINTER_FLAG_ALLOW_REPORT});
    packet(turn(s, 60), "\x1b[M\x60!!");
    packet(turn(s, 180, 0, true, 4, 1520), ""); // Row 96, horizontal axis.
    packet(turn(s, 60, 0, true), "");
    packet(turn(s, -60, 0, true, 4, 1520), "");
    packet(turn(s, 60, 0, true), "\x1b[Mc!!");

    assert(write(s, "\x1b[120;1H\r\n") == PT_OK && stateOf(s).scroll_offset);
    packet(turn(s, 60, PT_SHIFT), "");
    packet(turn(s, 60, 0, false, 760), ""); // Still an app route: discard incompatible local carry.
    packet(turn(s, 60, PT_SHIFT), "");
    assert(stateOf(s).viewport_active);
    pt_surface_destroy(&s);
}

static void alternateWheel()
{
    auto s = mouseSurface("\x1b[?1049;1007;9001h\x1b[?1lalt");
    selectCells(s, {0, 0}, {2, 0});
    packet(turn(s, 120, PT_CTRL), "", 0);
    packet(turn(s, 120, PT_SHIFT), "", 0);
    packet(turn(s, 120, 0, true), "", 0);
    packet(wheel(s, 120), "", 0); // No writable transport.
    packet(turn(s, 60), "");
    packet(turn(s, 120, PT_CTRL), "", 0); // No carry mutation.
    packet(turn(s, 60), "\x1b[A");
    packet(turn(s, -240, PT_ALT), "\x1b[B", PT_POINTER_HANDLED, 2);
    assert(write(s, "\x1b[?1h") == PT_OK);
    packet(turn(s, 120), "\x1bOA");
    packet(turn(s, -80), "");
    rejectBurst(s, -512 * 120 - 40);
    packet(turn(s, -40), "\x1bOB");
    packet(turn(s, 80), "");
    assert(write(s, "\x1b[?1007l\x1b[?1007h") == PT_OK);
    packet(turn(s, 40), "");
    assert(write(s, "\x1b[?1000;1006h") == PT_OK);
    packet(turn(s, 80), "");
    packet(turn(s, 40), "\x1b[<64;1;1M");
    assert(write(s, "\x1b[?9h") == PT_OK);
    packet(turn(s, 120), ""); // Neither a legacy wheel report nor an arrow.
    assert(write(s, "\x1b[?9l") == PT_OK);
    packet(turn(s, 80), "");
    packet(turn(s, 40), "\x1bOA");
    assert(write(s, "\x1b[?1007l") == PT_OK);
    packet(turn(s, 120), "", 0);
    assert(selected(s) == "alt");
    assert(write(s, "\x1b[?1007h") == PT_OK);
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    packet(turn(s, 120), "", 0);
    pt_surface_destroy(&s);
}

static void scrollRequestCarry()
{
    auto s = dragHistory();
    pt_changed_flags changed;
    auto atBottom = [&] {
        assert(pt_surface_scroll_to(s, UINT64_MAX, &changed) == PT_OK && !changed);
        assert(pt_surface_scroll_by(s, 1, &changed) == PT_OK && !changed);
    };
    assert(write(s, "\x1b[?1002;1006h") == PT_OK);
    packet(turn(s, 60), "");
    packet(turn(s, -60, 0, true), "");
    atBottom();
    packet(turn(s, 60), "\x1b[<64;1;1M");
    packet(turn(s, -60, 0, true), "\x1b[<66;1;1M");
    packet(turn(s, 60), "");
    assert(pt_surface_scroll_by(s, -1, &changed) == PT_OK && !stateOf(s).viewport_active);
    assert(pt_surface_scroll_to(s, UINT64_MAX, &changed) == PT_OK && stateOf(s).viewport_active);
    packet(turn(s, 60), ""); // Entering history really did invalidate the app carry.
    assert(write(s, "\x1b[?1002l\x1b[?1049;1007h\x1b[?1l") == PT_OK);
    packet(turn(s, 60), "");
    atBottom();
    packet(turn(s, 60), "\x1b[A");
    pt_surface_destroy(&s);
}

static void x10WheelFiltering()
{
    auto s = dragHistory();
    auto bottom = stateOf(s).scroll_offset;
    assert(write(s, "\x1b[?9;1006h") == PT_OK);
    packet(turn(s, 60, PT_SHIFT), "");
    packet(turn(s, 120, 0, false, -1), ""); // Filter even in the dead zone; discard local carry.
    packet(turn(s, 60, PT_SHIFT), "");
    assert(stateOf(s).scroll_offset == bottom);
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 1, 10), "\x1b[<0;1;1M", captured);
    packet(turn(s, 120, 0, false, -1), "", captured);
    assert(write(s, "\x1b[?2026h") == PT_OK && stateOf(s).render_hold);
    packet(turn(s, 120), "", captured);
    assert(write(s, "\x1b[?2026l") == PT_OK);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1, 10), "");

    packet(turn(s, 60, PT_SHIFT), "");
    assert(stateOf(s).scroll_offset == bottom);
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 1, 10), "\x1b[<0;1;1M", captured);
    packet(turn(s, 120, PT_CTRL, false, -1), "", PT_POINTER_CAPTURE);
    assert(write(s, "\x1b[?2026h") == PT_OK);
    packet(turn(s, 120, PT_CTRL), "", PT_POINTER_CAPTURE);
    assert(write(s, "\x1b[?2026l") == PT_OK);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1, 10), "");
    packet(turn(s, 60, PT_SHIFT), ""); // Ctrl+wheel left the local half-detent alone.
    assert(stateOf(s).scroll_offset == bottom - 1);
    pt_surface_destroy(&s);
}

static void wheelOwnership()
{
    auto s = dragHistory();
    auto bottom = stateOf(s).scroll_offset;
    packet(turn(s, 60), "");
    packet(turn(s, 120, PT_CTRL), "", 0);
    assert(write(s, "\x1b[?1003h\x1b[?1003l") == PT_OK);
    packet(turn(s, 60), "");
    assert(write(s, "\x1b[?9;1006h") == PT_OK);
    packet(turn(s, 120), "");
    packet(turn(s, 120, PT_CTRL), "", 0);
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 1, 10), "\x1b[<0;1;1M", captured);
    packet(turn(s, 120, PT_CTRL), "", PT_POINTER_CAPTURE);
    packet(turn(s, 120, PT_SHIFT), "", captured);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1, 10), "");
    assert(stateOf(s).scroll_offset == bottom);

    assert(write(s, "\x1b[?1002h\x1b[>1s") == PT_OK);
    auto right = pointer(s, {.action = PT_POINTER_BEGIN, .mods = PT_SHIFT,
        .flags = PT_POINTER_FLAG_ALLOW_REPORT | PT_POINTER_FLAG_ALLOW_PASTE, .buttons = PT_BUTTON_RIGHT});
    packet(right, "", PT_POINTER_HANDLED | PT_POINTER_PASTE);
    packet(pointer(s, {.action = PT_POINTER_EXIT}), "", 0);
    packet(turn(s, -120), ""); // Neither exit nor releasing Shift cedes the chord.
    mouse(s, PT_POINTER_UPDATE, 0, 1, 10);
    packet(turn(s, -120), "\x1b[<65;1;1M");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 9, 50, PT_SHIFT), "", captured);
    constexpr auto scrolling = PT_POINTER_CAPTURE | PT_POINTER_AUTOSCROLL;
    auto drag = mouse(s, PT_POINTER_UPDATE, PT_BUTTON_LEFT, 1, -5);
    packet(drag, "", scrolling | PT_POINTER_HANDLED);
    auto horizontal = turn(s, 120, PT_CTRL, true);
    packet(horizontal, "", scrolling);
    assert(horizontal.autoscroll_interval_ms == drag.autoscroll_interval_ms);
    auto disabled = pointer(s, {.action = PT_POINTER_WHEEL, .wheel_delta = 120,
        .mods = PT_CTRL, .flags = PT_POINTER_FLAG_ALLOW_REPORT});
    packet(disabled, "", scrolling);
    assert(disabled.autoscroll_interval_ms == drag.autoscroll_interval_ms);
    packet(turn(s, 60, PT_CTRL), "", scrolling | PT_POINTER_HANDLED);
    assert(stateOf(s).scroll_offset == bottom);
    assert(write(s, "\x1b[?1002l") == PT_OK); // A local drag cannot switch wheel routes.
    packet(turn(s, 60, PT_CTRL), "", scrolling | PT_POINTER_HANDLED);
    assert(stateOf(s).scroll_offset == bottom - 1 && selected(s) == "1\n2\n3\n4");
    assert(write(s, "\x1b[?1003h") == PT_OK);
    packet(pointer(s, {.action = PT_POINTER_SYNC}), "", scrolling);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 9, 10), "");
    assert(selected(s) == "1\n2\n3\n4");
    packet(turn(s, -120), ""); // Local while in history.
    assert(stateOf(s).viewport_active);
    packet(turn(s, 120), "\x1b[<64;1;1M");
    packet(mouse(s, PT_POINTER_BEGIN, PT_BUTTON_LEFT, 1, 10), "\x1b[<0;1;1M", captured);
    packet(wheel(s, 120), "", 0); // Lost report permission: cancel, don't switch owners mid-gesture.
    assert(stateOf(s).viewport_active);
    packet(mouse(s, PT_POINTER_UPDATE, 0, 1, 10), "", 0);
    packet(wheel(s, 120), ""); // A new read-only wheel is local.
    assert(stateOf(s).scroll_offset == bottom - 1);
    packet(turn(s, -120), "");
    packet(turn(s, 120, PT_CTRL | PT_SHIFT), "");
    assert(stateOf(s).scroll_offset == bottom - 1);
    packet(turn(s, -120), "");
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    packet(turn(s, 120), "");
    assert(stateOf(s).scroll_offset == bottom - 1);
    pt_surface_destroy(&s);
}

static pt_pointer_event minimalEvent(uint32_t action)
{
    pt_pointer_event event{.action = action};
    if (action == PT_POINTER_BEGIN) event.buttons = PT_BUTTON_LEFT;
    return event;
}

static void pointerContracts()
{
    auto s = openSurface();
    auto before = stateOf(s);
    auto reject = [&](pt_pointer_event event) { rejectPointer(s, event); };
    reject({});
    reject({.action = 10});
    reject({.x_px = NAN, .action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    reject({.y_px = INFINITY, .action = PT_POINTER_UPDATE});
    reject({.action = PT_POINTER_UPDATE, .mods = 1024});
    reject({.action = PT_POINTER_HOVER, .flags = PT_POINTER_FLAG_ALLOW_LINK});
    reject({.action = PT_POINTER_BEGIN, .flags = PT_POINTER_FLAG_LINK_ONLY, .buttons = PT_BUTTON_LEFT});
    reject({.action = PT_POINTER_HOVER, .presented_revision = 1});
    reject({.action = PT_POINTER_UPDATE, .buttons = 32});
    reject({.action = PT_POINTER_BEGIN});
    reject({.action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT | PT_BUTTON_RIGHT});
    reject({.presented_scroll_offset = 1, .action = PT_POINTER_HOVER, .flags = PT_POINTER_FLAG_ALLOW_REPORT});
    for (uint32_t action = PT_POINTER_BEGIN; action <= PT_POINTER_CANCEL; ++action) {
        if (action != PT_POINTER_BEGIN) {
            reject({.time_ns = 1, .action = action});
            reject({.action = action, .repeat_width_px = 1});
            if (action != PT_POINTER_UPDATE) reject({.action = action, .buttons = PT_BUTTON_LEFT});
        }
        if (action != PT_POINTER_WHEEL) {
            auto invalid = minimalEvent(action);
            invalid.wheel_lines = 1;
            reject(invalid);
            invalid = minimalEvent(action);
            invalid.flags = PT_POINTER_FLAG_HORIZONTAL;
            reject(invalid);
        }
        if (action >= PT_POINTER_EXIT) reject({.action = action, .flags = PT_POINTER_FLAG_ALLOW_REPORT});
        if (action >= PT_POINTER_EXIT || action == PT_POINTER_UPDATE)
            reject({.action = action, .flags = PT_POINTER_FLAG_CHECK_SCROLL_OFFSET});
    }
    pt_pointer_event press{.action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT};
    pt_pointer_result result{1, 2, 3, 4};
    assert(pt_surface_pointer(nullptr, &press, &result) == PT_INVALID_ARG && !result.changed);
    assert(pt_surface_pointer(s, nullptr, &result) == PT_INVALID_ARG);
    assert(pt_surface_pointer(s, &press, nullptr) == PT_INVALID_ARG);
    size_t length = 1;
    assert(pt_surface_read_selection_utf8(s, nullptr, 1, &length) == PT_INVALID_ARG && !length);
    assert(pt_surface_read_selection_utf8(s, nullptr, 0, nullptr) == PT_INVALID_ARG);
    uint32_t value = PT_REQUEST_TEXT;
    assert(pt_surface_take_request(s, 0, nullptr, 0, &length, &value) == PT_INVALID_ARG && !length && !value);
    assert(pt_surface_take_request(s, PT_REQUEST_POINTER_COPY, nullptr, 1, &length, &value) == PT_INVALID_ARG);
    assert(pt_surface_copy_selection(s, 2, nullptr, 0, &length, &result.changed) == PT_INVALID_ARG);
    assert(pt_surface_copy_selection(s, 1, nullptr, 0, &length, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_encode_paste(s, nullptr, 0, 2, nullptr, 0, &length) == PT_INVALID_ARG && !length);
    pt_changed_flags flags = 1;
    assert(pt_surface_scroll_by(nullptr, 1, &flags) == PT_INVALID_ARG && !flags);
    assert(pt_surface_scroll_by(s, 1, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_clear_selection(s, nullptr) == PT_INVALID_ARG);
    flags = 1;
    assert(pt_surface_clear_selection(nullptr, &flags) == PT_INVALID_ARG && !flags);
    assert(stateOf(s).revision == before.revision && write(s, "still live") == PT_OK);
    pt_surface_destroy(&s);
}

static void interactionPhases()
{
    pt_surface* s;
    auto blocked = [&](pt_status expected = PT_INVALID_STATE) {
        auto before = stateOf(s);
        for (uint32_t action = PT_POINTER_BEGIN; action <= PT_POINTER_CANCEL; ++action) {
            auto event = minimalEvent(action);
            pt_pointer_result result{1, 2, 3, 4};
            bool safe = expected != PT_FAULTED && (action == PT_POINTER_CANCEL || action == PT_POINTER_SYNC || action == PT_POINTER_EXIT);
            assert(pt_surface_pointer(s, &event, &result) == (safe ? PT_OK : expected));
            assert(!result.changed && !result.effects && !result.autoscroll_interval_ms);
            assert(result.mapping_epoch == (safe ? before.mapping_epoch : 0));
        }
        size_t length = 1;
        pt_changed_flags flags = 1;
        assert(pt_surface_read_selection_utf8(s, nullptr, 0, &length) == expected && !length);
        assert(pt_surface_copy_selection(s, 1, nullptr, 0, &length, &flags) == expected && !length && !flags);
        uint32_t value = PT_REQUEST_TEXT;
        assert(pt_surface_take_request(s, PT_REQUEST_POINTER_COPY, nullptr, 0, &length, &value) == expected && !length && !value);
        assert(pt_surface_scroll_by(s, 1, &flags) == expected && !flags);
        flags = 1;
        assert(pt_surface_clear_selection(s, &flags) == expected && !flags);
        assert(stateOf(s).revision == before.revision);
    };
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    blocked();
    assert(pt_surface_begin(s, PT_SOURCE_VT_REPAINT, nullptr) == PT_OK);
    blocked();
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    blocked();
    pt_surface_destroy(&s);
    Snapshot snapshot("data");
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    blocked();
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK && stateOf(s).phase == PT_PHASE_READY);
    blocked();
    assert(pt_surface_end(s, PT_END_CANCEL, nullptr) == PT_OK);
    blocked();
    pt_surface_destroy(&s);
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_FAULTED);
    blocked(PT_FAULTED);
    pt_surface_destroy(&s);
    s = openSurface();
    assert(write(s, numberedHistory()) == PT_OK && pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    pt_changed_flags flags;
    assert(pt_surface_scroll_by(s, INT64_MIN, &flags) == PT_OK && flags);
    pointer(s, {.action = PT_POINTER_BEGIN, .buttons = PT_BUTTON_LEFT});
    pointer(s, {.x_px = 4. * stateOf(s).cell_width_px - .1, .action = PT_POINTER_UPDATE, .buttons = PT_BUTTON_LEFT});
    uint8_t bytes[4];
    size_t len;
    assert(pt_surface_copy_selection(s, 1, bytes, sizeof bytes, &len, &flags) == PT_OK && (flags & PT_CHANGED_SELECTION));
    assert(len == 4 && !memcmp(bytes, "0001", 4));
    pt_surface_destroy(&s);
}

static void scrollback()
{
    pt_surface* s;
    pt_config config{12, 4};
    s = openSurface(&config);
    auto history = numberedHistory();
    assert(write(s, history) == PT_OK);
    auto bottom = stateOf(s);
    assert(bottom.viewport_active && bottom.total_rows == 4201 && bottom.visible_rows == 4 && bottom.scroll_offset == 4197);
    pt_changed_flags flags;
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK && flags == (PT_CHANGED_SCROLLBAR | PT_CHANGED_STATE | PT_CHANGED_FRAME));
    auto top = stateOf(s);
    assert(!top.viewport_active && !top.scroll_offset && rowText(s, 0) == "0001-abcdefg" && rowText(s, 1) == "WRAPPED");
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK && !flags && stateOf(s).revision == top.revision);
    assert(pt_surface_scroll_to(s, 2, &flags) == PT_OK && rowText(s, 0) == "0002-abcdefg");
    assert(pt_surface_scroll_to(s, UINT64_MAX - 1, &flags) == PT_OK && stateOf(s).scroll_offset == bottom.scroll_offset);
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK);
    assert(pt_surface_scroll_to(s, UINT64_MAX, &flags) == PT_OK && stateOf(s).viewport_active);
    assert(write(s, "\x1b[?1049h") == PT_OK);
    auto alt = stateOf(s);
    assert(alt.total_rows == alt.visible_rows && pt_surface_scroll_to(s, 0, &flags) == PT_OK && !flags);
    assert(stateOf(s).revision == alt.revision);
    assert(write(s, "\x1b[?1049l") == PT_OK);
    pt_layout_result layout;
    pt_appearance disabled{.disable_scrollback = 1};
    assert(pt_surface_set_appearance(s, &disabled, &layout) == PT_OK && (layout.changed & PT_CHANGED_SCROLLBAR));
    assert(write(s, "\n\n\n\n") == PT_OK && stateOf(s).total_rows == 4);
    assert(pt_surface_set_appearance(s, nullptr, &layout) == PT_OK);
    assert(write(s, "\n\n\n\n") == PT_OK && stateOf(s).total_rows == 8);
    pt_surface_destroy(&s);

    for (uint32_t limit : {0u, 1000u}) {
        pt_appearance appearance{.scrollback_rows = limit};
        pt_config bounded{80, 30, &appearance};
        s = openSurface(&bounded);
        auto rows = limit ? limit : 10000u;
        assert(write(s, std::string(rows + 29, '\n')) == PT_OK && stateOf(s).scroll_offset == rows);
        // Ghostty evicts whole history pages, not individual lines.
        assert(write(s, "\n") == PT_OK);
        assert(stateOf(s).scroll_offset < rows);
        pt_surface_destroy(&s);
    }
}

static std::string encode(pt_surface* s, const pt_key_event& key, uint32_t outcome = PT_KEY_OUTCOME_SCROLL_TO_BOTTOM)
{
    auto revision = stateOf(s).revision;
    pt_key_result result;
    auto call = [&](uint8_t* buf, size_t cap) {
        result = {123, 123, 123};
        auto status = pt_surface_encode_key(s, &key, buf, cap, &result);
        assert(result.outcome == outcome && !result._reserved && stateOf(s).revision == revision);
        return status;
    };
    auto status = call(nullptr, 0);
    if (status == PT_OK && !result.written) return {};
    assert(status == PT_BUFFER_TOO_SMALL && result.written);
    std::string bytes(result.written, ' ');
    auto buf = reinterpret_cast<uint8_t*>(bytes.data());
    assert(call(buf, bytes.size() - 1) == PT_BUFFER_TOO_SMALL && result.written == bytes.size());
    assert(call(buf, bytes.size()) == PT_OK && result.written == bytes.size());
    return bytes;
}

static void invalidInput()
{
    auto s = openSurface();
    pt_key_event key{.code = PT_KEY_ENTER};
    assert(pt_surface_encode_key(s, &key, nullptr, 0, nullptr) == PT_INVALID_ARG);
    auto invalid = [](pt_surface* surface, const pt_key_event* event, size_t cap = 0) {
        pt_key_result result{1, 2, 3};
        assert(pt_surface_encode_key(surface, event, nullptr, cap, &result) == PT_INVALID_ARG);
        assert(!result.written && !result.outcome && !result._reserved);
    };
    invalid(nullptr, &key);
    invalid(s, nullptr);
    invalid(s, &key, 1);
    for (auto bad : {pt_key_event{.code = 0xffff}, {.action = 3}, {.mods = 1024}, {.consumed_mods = 1024},
                     {.flags = 64}, {.utf8_len = 1}, {.virtual_key = 256}, {.scan_code = 256},
                     {.unshifted_codepoint = 0x110000}, {.unshifted_codepoint = 0xd800}, {.unshifted_codepoint = 0xdfff}})
        invalid(s, &bad);
    assert(encode(s, key) == "\r");
    key.code = PT_KEY_A;
    key.flags = PT_KEY_FLAG_COMPOSING;
    key.unshifted_codepoint = 0x10ffff;
    key.virtual_key = key.scan_code = 255;
    key.utf8 = reinterpret_cast<const uint8_t*>("a");
    key.utf8_len = 1;
    assert(encode(s, key, 0).empty());
    pt_surface_destroy(&s);
}

static void inactiveInput()
{
    auto check = [](pt_surface* s, uint32_t phase) {
        assert(stateOf(s).phase == phase);
        pt_key_event key{.code = PT_KEY_ENTER};
        assert(encode(s, key, 0).empty());
        size_t len = 123;
        const uint8_t text = 'x';
        assert(pt_surface_encode_paste(s, &text, 1, 0, nullptr, 0, &len) == PT_OK && !len);
        pt_focus_result focus;
        assert(pt_surface_set_focused(s, 1, 1, &focus) == PT_OK && !focus.report_len && (focus.changed & PT_CHANGED_CURSOR));
        assert(pt_surface_set_focused(s, 0, 1, &focus) == PT_OK && !focus.report_len && (focus.changed & PT_CHANGED_CURSOR));
    };
    pt_surface* s;
    assert(pt_surface_create(nullptr, &s) == PT_OK);
    check(s, PT_PHASE_UNOPENED);
    assert(pt_surface_begin(s, PT_SOURCE_VT_REPAINT, nullptr) == PT_OK);
    assert(write(s, "\x1b[?1004h") == PT_OK);
    check(s, PT_PHASE_PRIMING_VT);
    assert(pt_surface_commit_initial_vt(s, nullptr) == PT_OK);
    assert(pt_surface_end(s, PT_END_EOF, nullptr) == PT_OK);
    check(s, PT_PHASE_ENDED);
    pt_surface_destroy(&s);
    Snapshot snapshot("\x1b[?1004h");
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    check(s, PT_PHASE_READING_SNAPSHOT);
    assert(write(s, snapshot.bytes.substr(0, snapshot.ready)) == PT_OK);
    assert(stateOf(s).input_modes & PT_FOCUS_REPORTING);
    check(s, PT_PHASE_READY);
    assert(pt_surface_end(s, PT_END_CANCEL, nullptr) == PT_OK);
    check(s, PT_PHASE_CANCELLED);
    pt_surface_destroy(&s);
}

static void scrollOnInput()
{
    auto s = openSurface();
    assert(write(s, "\x1b[?9001h") == PT_OK);
    pt_key_event key{.virtual_key = 16, .scan_code = 42, .flags = PT_KEY_FLAG_ALLOW_WIN32_INPUT};
    for (auto code : {PT_KEY_SHIFT_LEFT, PT_KEY_SHIFT_RIGHT, PT_KEY_CONTROL_LEFT, PT_KEY_CONTROL_RIGHT,
                      PT_KEY_ALT_LEFT, PT_KEY_ALT_RIGHT, PT_KEY_META_LEFT, PT_KEY_META_RIGHT, PT_KEY_CAPS_LOCK,
                      PT_KEY_NUM_LOCK, PT_KEY_SCROLL_LOCK, PT_KEY_FN, PT_KEY_FN_LOCK, PT_KEY_KANA_MODE,
                      PT_KEY_CONVERT, PT_KEY_NON_CONVERT}) {
        key.code = code;
        assert(!encode(s, key, 0).empty());
    }
    key.code = PT_KEY_A;
    key.virtual_key = 'A';
    key.scan_code = 30;
    key.flags |= PT_KEY_FLAG_HAS_UNICODE_CHAR;
    assert(encode(s, key) == "\x1b[65;30;0;1;0;1_");
    key.action = PT_REPEAT;
    assert(encode(s, key) == "\x1b[65;30;0;1;0;1_");
    key.action = PT_RELEASE;
    assert(encode(s, key, 0) == "\x1b[65;30;0;0;0;1_");
    pt_surface_destroy(&s);
}

static void userInput()
{
    auto s = openSurface();
    pt_key_event key{};
    key.code = PT_KEY_ARROW_UP;
    key.action = PT_PRESS;
    key.virtual_key = 38;
    key.scan_code = 72;
    key.flags = PT_KEY_FLAG_EXTENDED | PT_KEY_FLAG_HAS_UNICODE_CHAR | PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, key) == "\x1b[A");
    assert(write(s, "\x1b[?1h") == PT_OK && encode(s, key) == "\x1bOA");
    assert(write(s, "\x1b[?1l") == PT_OK && encode(s, key) == "\x1b[A");
    key.action = PT_RELEASE;
    assert(encode(s, key, 0).empty());
    key.action = PT_PRESS;
    assert(write(s, "\x1b[?9001h") == PT_OK);
    key.flags &= ~PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, key) == "\x1b[A");
    key.flags |= PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, key) == "\x1b[38;72;0;1;256;1_");
    assert(write(s, "\x1b[>1u") == PT_OK && stateOf(s).kitty_keyboard_flags == 1);
    assert(encode(s, key) == "\x1b[A");
    pt_key_event escape{};
    escape.code = PT_KEY_ESCAPE;
    escape.action = PT_PRESS;
    escape.virtual_key = 27;
    escape.scan_code = 1;
    escape.flags = PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, escape) == "\x1b[27u");
    escape.mods = PT_SHIFT | PT_CTRL;
    assert(encode(s, escape) == "\x1b[27;6u");
    assert(write(s, "\x1b[<u") == PT_OK && encode(s, key) == "\x1b[38;72;0;1;256;1_");
    assert(write(s, "\x1b[?9001l") == PT_OK && encode(s, key) == "\x1b[A");
    pt_surface_destroy(&s);
}

static void setText(pt_key_event& key, std::string_view text)
{
    key.utf8 = reinterpret_cast<const uint8_t*>(text.data());
    key.utf8_len = text.size();
}

static void keyboardProtocols()
{
    auto s = openSurface();
    constexpr auto win32 = PT_KEY_FLAG_HAS_UNICODE_CHAR | PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    pt_key_event escape{.code = PT_KEY_ESCAPE, .virtual_key = 27, .scan_code = 1, .unicode_char = 27, .flags = win32};
    assert(encode(s, escape) == "\x1b");
    pt_key_event chord{.code = PT_KEY_DIGIT_1, .unshifted_codepoint = '1', .mods = PT_CTRL | PT_SHIFT,
        .virtual_key = '1', .scan_code = 2, .flags = win32};
    setText(chord, "!");
    assert(encode(s, chord) == "\x1b[33;5u");
    assert(write(s, "\x1b[?9001h") == PT_OK && encode(s, chord) == "\x1b[49;2;0;1;24;1_");
    assert(write(s, "\x1b[>4;2m") == PT_OK && encode(s, chord) == "\x1b[27;6;33~");

    pt_key_event shifted{.code = PT_KEY_A, .unshifted_codepoint = 'a', .mods = PT_SHIFT, .consumed_mods = PT_SHIFT,
        .virtual_key = 'A', .scan_code = 30, .unicode_char = 'A', .flags = win32};
    setText(shifted, "A");
    pt_key_event shift{.code = PT_KEY_SHIFT_LEFT, .mods = PT_SHIFT, .virtual_key = 16, .scan_code = 42, .flags = win32};
    for (unsigned flags = 1; flags <= 31; ++flags) {
        assert(write(s, "\x1b[>" + std::to_string(flags) + "u") == PT_OK && stateOf(s).kitty_keyboard_flags == flags);
        // Ghostty 1.1.0 disambiguates Escape for every nonzero combination,
        // including when DISAMBIGUATE is the only flag or is absent.
        assert(encode(s, escape) == "\x1b[27u");
        bool events = flags & 2, alternates = flags & 4, all = flags & 8, associated = flags & 16;
        std::string prefix = alternates ? "\x1b[49:33;6" : "\x1b[49;6";
        auto key = chord;
        assert(encode(s, key) == prefix + "u");
        key.action = PT_REPEAT;
        assert(encode(s, key) == prefix + (events ? ":2u" : "u"));
        key.action = PT_RELEASE;
        setText(key, {});
        assert(encode(s, key, 0) == (events ? "\x1b[49;6:3u" : ""));
        assert(encode(s, shift, 0) == (all ? "\x1b[57441;2u" : ""));
        std::string letter = alternates ? "\x1b[97:65;2" : "\x1b[97;2";
        assert(encode(s, shifted) == (all ? letter + (associated ? ";65u" : "u") : "A"));
        assert(write(s, "\x1b[<u") == PT_OK && encode(s, chord) == "\x1b[27;6;33~");
    }
    assert(write(s, "\x1b[>4;1m") == PT_OK && encode(s, chord) == "\x1b[49;2;0;1;24;1_");
    assert(write(s, "\x1b[>31u") == PT_OK);
    shifted.mods = PT_CTRL | PT_SHIFT;
    shifted.consumed_mods = 0;
    shifted.unshifted_codepoint = U'ф';
    setText(shifted, "Ф");
    assert(encode(s, shifted) == "\x1b[1092:1060:97;6u");
    shifted.unshifted_codepoint = 0x1f600;
    assert(encode(s, shifted) == "\x1b[128512:1060:97;6u");
    pt_surface_destroy(&s);
}

static void restoredAutoRepeat()
{
    // The two snapshots have DECARM off, but only ours defaults to on after reset.
    Snapshot disabled("\x1b[?8l");
    const pt_key_event repeat{.code = PT_KEY_ARROW_UP, .action = PT_REPEAT};
    for (auto snapshot : {std::string_view(disabled.bytes), kittyGraysSnapshot()}) {
        auto s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
        assert(write(s, snapshot) == PT_OK && stateOf(s).phase == PT_PHASE_LIVE);
        assert(!(stateOf(s).input_modes & PT_AUTOREPEAT));
        assert(encode(s, repeat, PT_KEY_OUTCOME_SUPPRESSED_REPEAT).empty());

        pt_changed_flags changed;
        assert(pt_surface_reset(s, &changed) == PT_OK && (changed & PT_CHANGED_MODES));
        assert((stateOf(s).input_modes & PT_AUTOREPEAT) && encode(s, repeat) == "\x1b[A");
        assert(write(s, "\x1b[?8l") == PT_OK && !(stateOf(s).input_modes & PT_AUTOREPEAT));
        assert(write(s, "\x1b" "c") == PT_OK); // RIS
        assert((stateOf(s).input_modes & PT_AUTOREPEAT) && encode(s, repeat) == "\x1b[A");
        pt_surface_destroy(&s);
    }
}

static void repeatAndAltNumpad()
{
    auto s = openSurface();
    pt_key_event key{.code = PT_KEY_NUMPAD_1, .unshifted_codepoint = '1', .mods = PT_ALT,
        .virtual_key = 97, .scan_code = 79,
        .flags = PT_KEY_FLAG_ALT_NUMPAD_CANDIDATE | PT_KEY_FLAG_ALLOW_WIN32_INPUT | PT_KEY_FLAG_HAS_UNICODE_CHAR};
    assert(encode(s, key, PT_KEY_OUTCOME_ALT_NUMPAD).empty());
    assert(write(s, "\x1b[?8l") == PT_OK);
    key.action = PT_REPEAT;
    assert(encode(s, key, PT_KEY_OUTCOME_SUPPRESSED_REPEAT).empty());
    assert(write(s, "\x1b[?9001h") == PT_OK);
    assert(encode(s, key, PT_KEY_OUTCOME_SUPPRESSED_REPEAT).empty());
    key.action = PT_PRESS;
    assert(encode(s, key) == "\x1b[97;79;0;1;34;1_");
    key.flags &= ~PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, key, PT_KEY_OUTCOME_ALT_NUMPAD).empty());
    assert(write(s, "\x1b[>4;2m") == PT_OK && encode(s, key) == "1");
    assert(write(s, "\x1b[>3u") == PT_OK && encode(s, key) == "\x1b[57400;3u");
    key.action = PT_REPEAT;
    assert(encode(s, key, PT_KEY_OUTCOME_SUPPRESSED_REPEAT).empty());
    key.action = PT_RELEASE;
    assert(encode(s, key, 0) == "\x1b[57400;3:3u");
    key.action = PT_REPEAT;
    assert(write(s, "\x1b[?8h") == PT_OK && encode(s, key) == "\x1b[57400;3:2u");
    pt_surface_destroy(&s);
}

static void legacyModes()
{
    auto s = openSurface();
    pt_key_event backspace{.code = PT_KEY_BACKSPACE};
    pt_key_event alt{.code = PT_KEY_A, .unshifted_codepoint = 'a', .mods = PT_ALT};
    setText(alt, "a");
    assert(encode(s, backspace) == "\x7f" && encode(s, alt) == "\x1b" "a");
    assert(write(s, "\x1b[?67h\x1b[?1036l") == PT_OK);
    assert(encode(s, backspace) == "\b" && encode(s, alt) == "a");

    pt_key_event key{.code = PT_KEY_NUMPAD_DECIMAL, .unshifted_codepoint = '.', .mods = PT_NUM_LOCK,
        .virtual_key = 110, .scan_code = 83, .unicode_char = U'٫',
        .flags = PT_KEY_FLAG_HAS_UNICODE_CHAR | PT_KEY_FLAG_ALLOW_WIN32_INPUT};
    for (auto separator : {".", ",", "٫"}) {
        setText(key, separator);
        assert(encode(s, key) == separator);
    }
    key.mods |= PT_CTRL;
    assert(encode(s, key) == ".");
    key.mods = PT_NUM_LOCK;
    assert(write(s, "\x1b[?66h\x1b[?1035l") == PT_OK && encode(s, key) == "\x1bOn");
    assert(write(s, "\x1b[?1035h") == PT_OK && encode(s, key) == "٫");
    assert(encode(s, {.code = PT_KEY_NUMPAD_DELETE}) == "\x1b[3~");
    assert(write(s, "\x1b[?66l\x1b[?9001h") == PT_OK && encode(s, key) == "\x1b[110;83;1643;1;32;1_");
    assert(write(s, "\x1b[>4;2m") == PT_OK && encode(s, key) == ".");
    assert(write(s, "\x1b[>8u") == PT_OK && encode(s, key) == "\x1b[57409;129u");
    pt_surface_destroy(&s);
}

static void composedText()
{
    auto s = openSurface();
    pt_key_event key{.code = PT_KEY_E, .unshifted_codepoint = 'e', .mods = PT_SHIFT, .consumed_mods = PT_SHIFT,
        .virtual_key = 'E', .scan_code = 18, .unicode_char = U'É',
        .flags = PT_KEY_FLAG_COMPOSED_TEXT | PT_KEY_FLAG_HAS_UNICODE_CHAR | PT_KEY_FLAG_ALLOW_WIN32_INPUT};
    auto commit = [&] {
        setText(key, "É");
        assert(encode(s, key) == "É");
        key.flags |= PT_KEY_FLAG_COMPOSING;
        assert(encode(s, key) == "É");
        key.flags &= ~PT_KEY_FLAG_COMPOSING;
    };
    commit();
    assert(write(s, "\x1b[?9001h") == PT_OK && encode(s, key) == "\x1b[69;18;201;1;16;1_");
    key.action = PT_RELEASE;
    key.mods = 0;
    setText(key, {});
    assert(encode(s, key, 0) == "\x1b[69;18;201;0;0;1_");
    for (auto mode : {"\x1b[>4;2m", "\x1b[>31u"}) {
        assert(write(s, mode) == PT_OK);
        key.action = PT_PRESS;
        key.mods = PT_SHIFT;
        commit();
        setText(key, "'"); // Flushed accent of a failed composition.
        assert(encode(s, key) == "'");
        key.action = PT_RELEASE;
        setText(key, {});
        assert(encode(s, key, 0).empty());
    }
    pt_surface_destroy(&s);
}

static void win32Text()
{
    auto s = openSurface();
    assert(write(s, "\x1b[?9001h") == PT_OK);
    pt_key_event key{.code = PT_KEY_A, .unshifted_codepoint = 'a', .mods = PT_CTRL | PT_SHIFT,
        .virtual_key = 'A', .scan_code = 30, .unicode_char = 1,
        .flags = PT_KEY_FLAG_HAS_UNICODE_CHAR | PT_KEY_FLAG_ALLOW_WIN32_INPUT};
    setText(key, "Aa"); // Multi-character layout text must not displace the control record.
    assert(encode(s, key) == "\x1b[65;30;1;1;24;1_");
    key.unicode_char = 0x7f;
    assert(encode(s, key) == "\x1b[65;30;127;1;24;1_");
    key.mods = 0;
    key.unicode_char = 0xde00;
    setText(key, "😀");
    assert(encode(s, key) == "\x1b[65;30;55357;1;0;1_\x1b[65;30;56832;1;0;1_");
    key.unicode_char = 'a';
    setText(key, "a");
    key.mods = PT_CTRL | PT_ALT | PT_NUM_LOCK | PT_CAPS_LOCK;
    assert(encode(s, key) == "\x1b[65;30;97;1;170;1_");
    key.mods |= PT_RIGHT_CTRL | PT_RIGHT_ALT;
    assert(encode(s, key) == "\x1b[65;30;97;1;165;1_");
    pt_surface_destroy(&s);
}

static void altGr()
{
    auto s = openSurface();
    pt_key_event key{};
    key.code = PT_KEY_Q;
    key.action = PT_PRESS;
    key.virtual_key = 'Q';
    key.scan_code = 0x10;
    key.unshifted_codepoint = 'q';
    key.mods = PT_CTRL | PT_ALT | PT_RIGHT_ALT;
    key.consumed_mods = key.mods;
    setText(key, "@");
    key.flags = PT_KEY_FLAG_HAS_UNICODE_CHAR;
    key.unicode_char = '@';
    assert(encode(s, key) == "@");
    assert(write(s, "\x1b[?9001h") == PT_OK && encode(s, key) == "@");
    key.flags |= PT_KEY_FLAG_ALLOW_WIN32_INPUT;
    assert(encode(s, key) == "\x1b[81;16;64;1;9;1_");
    assert(write(s, "\x1b[>4;2m") == PT_OK && encode(s, key) == "@");
    assert(write(s, "\x1b[>8u") == PT_OK);
    assert(encode(s, key) == "\x1b[113;7u");
    assert(write(s, "\x1b[?9001l") == PT_OK && encode(s, key) == "\x1b[113;7u");
    assert(write(s, "\x1b[<u") == PT_OK);
    assert(write(s, "\x1b[>4;0m") == PT_OK);
    key.code = PT_KEY_E;
    key.unshifted_codepoint = 'e';
    setText(key, "€");
    assert(encode(s, key) == "€");
    key.mods = PT_CTRL | PT_ALT;
    key.consumed_mods = 0;
    setText(key, "e");
    assert(encode(s, key) == "\x1b\x05");
    assert(write(s, "\x1b[>4;2m") == PT_OK && encode(s, key) == "\x1b[27;7;101~");
    pt_surface_destroy(&s);
}

static void paste()
{
    auto s = openSurface();
    pt_write_result out{};
    assert(write(s, "\x1b[6n", &out) == PT_OK && out.reply_remaining == 6);
    auto checkPaste = [&](std::string_view input, std::string_view expected, bool unsafe = false) {
        auto data = reinterpret_cast<const uint8_t*>(input.data());
        size_t len{};
        auto rev = stateOf(s).revision;
        uint8_t bytes[32]{0xff};
        if (unsafe) {
            assert(pt_surface_encode_paste(s, data, input.size(), 0, bytes, sizeof bytes, &len) == PT_REJECTED);
            assert(!len && bytes[0] == 0xff && stateOf(s).revision == rev);
        }
        assert(pt_surface_encode_paste(s, data, input.size(), unsafe, nullptr, 0, &len) == PT_BUFFER_TOO_SMALL);
        assert(len == expected.size() && len <= sizeof bytes);
        assert(pt_surface_encode_paste(s, data, input.size(), unsafe, bytes, len, &len) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), len) == expected && stateOf(s).revision == rev);
    };
    checkPaste("字", "字");
    checkPaste("a\r\nb", "a\rb", true);
    checkPaste("a\rb", "a\rb", true);
    checkPaste("a\n", "a\r", true);
    checkPaste("a\x1b[201~b", "a [201~b", true);
    assert(write(s, "\x1b[?2004h") == PT_OK);
    checkPaste("字", "\x1b[200~字\x1b[201~");
    checkPaste("a\r\nb", "\x1b[200~a\nb\x1b[201~");
    checkPaste("a\rb", "\x1b[200~a\rb\x1b[201~");
    checkPaste("a\n", "\x1b[200~a\n\x1b[201~");
    checkPaste("a\r\r\nb", "\x1b[200~a\r\nb\x1b[201~");
    checkPaste("a\x1b[201~b", "\x1b[200~a [201~b\x1b[201~", true);

    auto input = reinterpret_cast<const uint8_t*>("x\n");
    size_t len{};
    assert(pt_surface_encode_paste(s, input, 2, 0, nullptr, 0, &len) == PT_BUFFER_TOO_SMALL && len == 14);
    assert(write(s, "\x1b[?2004l") == PT_OK);
    uint8_t retry[14];
    assert(pt_surface_encode_paste(s, input, 2, 0, retry, len, &len) == PT_REJECTED && !len);
    uint8_t buf[32];
    assert(pt_surface_drain_replies(s, buf, sizeof buf, &out) == PT_OK && !out.reply_remaining);
    assert(std::string_view(reinterpret_cast<char*>(buf), out.reply_len) == "\x1b[1;1R");

    uint64_t start, epoch;
    assert(pt_surface_get_reset_epoch(s, &start) == PT_OK);
    assert(write(s, "\x1b[?1049h\x1b[?1049l\x1b") == PT_OK);
    assert(pt_surface_get_reset_epoch(s, &epoch) == PT_OK && epoch == start);
    assert(write(s, "c") == PT_OK);
    assert(pt_surface_get_reset_epoch(s, &epoch) == PT_OK && epoch != start);
    pt_surface_destroy(&s);
}

static void resetReplies()
{
    auto s = openSurface();
    pt_write_result out{};
    assert(write(s, "\x1b[6n", &out) == PT_OK && out.reply_remaining == 6);
    pt_changed_flags changed{};
    assert(pt_surface_reset(s, &changed) == PT_OK);
    assert(pt_surface_drain_replies(s, nullptr, 0, &out) == PT_OK && !out.reply_remaining);
    pt_surface_destroy(&s);
}

static void enableScrollbackDuringReflow()
{
    pt_surface* s;
    pt_appearance disabled{.disable_scrollback = 1};
    pt_config config{16, 8, &disabled};
    s = openSurface(&config);
    auto initial = stateOf(s);
    pt_viewport vp{16 * initial.cell_width_px, 8 * initial.cell_height_px, 1, 1};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    assert(write(s, "FIRST---89abcdef" + std::string(96, 'x')) == PT_OK);
    // Shrinking the grid must retain the newly wrapped rows under the new policy.
    pt_appearance larger{.font_size_dip = 28};
    pt_layout_result layout;
    assert(pt_surface_set_appearance(s, &larger, &layout) == PT_OK);
    auto after = stateOf(s);
    assert(after.total_rows > after.visible_rows);
    pt_changed_flags flags;
    assert(pt_surface_scroll_to(s, 0, &flags) == PT_OK && rowText(s, 0).starts_with("FIRST"));
    assert(pt_surface_scroll_to(s, UINT64_MAX, &flags) == PT_OK);
    // Growing the grid can bring history back into view before the new cap prunes it.
    assert(pt_surface_set_appearance(s, &disabled, &layout) == PT_OK);
    auto restored = stateOf(s);
    assert(restored.total_rows == restored.visible_rows && rowText(s, 0) == "FIRST---89abcdef");
    pt_surface_destroy(&s);
}

static void reflow()
{
    auto s = openSurface();
    auto initial = stateOf(s);
    pt_viewport vp{initial.cell_width_px * 8, initial.cell_height_px * 12, 1, 1};
    pt_layout_result layout;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK);
    assert(write(s, "abcdefghijkl\x1b[?2026h") == PT_OK);
    assert(rowText(s, 0) == "abcdefgh" && rowText(s, 1) == "ijkl");
    vp.width_px *= 2;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && !(layout.changed & PT_CHANGED_FRAME));
    assert(stateOf(s).render_hold && rowText(s, 0) == "abcdefghijkl" && rowText(s, 1).empty());
    pt_appearance font{.font_size_dip = 28};
    assert(pt_surface_set_appearance(s, &font, &layout) == PT_OK && (layout.changed & PT_CHANGED_GRID_SIZE));
    auto large = stateOf(s);
    assert(large.render_hold && !(layout.changed & PT_CHANGED_FRAME) && large.cols < 12);
    assert(rowText(s, 0) + rowText(s, 1) == "abcdefghijkl");
    assert(pt_surface_set_appearance(s, nullptr, &layout) == PT_OK);
    auto previous = stateOf(s);
    for (float dpi : {1.25f, 1.5f, 2.f}) {
        vp.scale_x = vp.scale_y = dpi;
        assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && (layout.changed & PT_CHANGED_CELL_SIZE));
        auto scaled = stateOf(s);
        assert(scaled.render_hold && !(layout.changed & PT_CHANGED_FRAME));
        assert(scaled.cell_width_px > previous.cell_width_px && scaled.cell_height_px > previous.cell_height_px);
        assert(scaled.cols == vp.width_px / scaled.cell_width_px && scaled.rows == vp.height_px / scaled.cell_height_px);
        previous = scaled;
    }
    assert(write(s, "\x1b[?1049h\x1b[HABCDEFGHIJKL") == PT_OK);
    auto first = rowText(s, 0), second = rowText(s, 1);
    assert(!second.empty() && first + second == "ABCDEFGHIJKL");
    vp.scale_x = vp.scale_y = 1;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && !(layout.changed & PT_CHANGED_FRAME));
    assert(stateOf(s).render_hold && rowText(s, 0) == first && rowText(s, 1) == second);
    assert(write(s, "\x1b[?1049l\x1b[?2026l") == PT_OK);
    assert(!stateOf(s).render_hold && rowText(s, 0) == "abcdefghijkl");
    pt_surface_destroy(&s);
}

static void sizeReports()
{
    auto s = openSurface();
    pt_changed_flags flags;
    assert(pt_surface_resize(s, 93, 27, 11, 19, &flags) == PT_OK);
    assert(replies(s, "\x1b[14t\x1b[1") == "\x1b[4;513;1023t");
    assert(replies(s, "6t\x1b[18t\x1b[19t") == "\x1b[6;19;11t\x1b[8;27;93t\x1b[9;27;93t");
    assert(replies(s, "\x1b_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\") == "\x1b_Gi=31;OK\x1b\\");
    pt_surface_destroy(&s);

    // The first live queries in the FINISH buffer see the new layout, not
    // the snapshot's grid or leftover panel pixels outside whole cells.
    Snapshot snapshot("\x1b[?2048h", {16, 4});
    s = openSurface(nullptr, PT_SOURCE_SNAPSHOT);
    assert(replies(s, snapshot.bytes.substr(0, snapshot.ready)).empty());
    pt_viewport vp{1027, 741, 1.5f, 1.5f};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    auto reply = replies(s, snapshot.bytes.substr(snapshot.ready) + "\x1b[14t\x1b[16t\x1b[18t");
    auto layout = stateOf(s);
    auto pair = [](uint32_t height, uint32_t width) { return std::to_string(height) + ";" + std::to_string(width) + "t"; };
    assert(layout.rows != 4 && layout.cols != 16);
    assert(reply == "\x1b[4;" + pair(layout.rows * layout.cell_height_px, layout.cols * layout.cell_width_px) +
        "\x1b[6;" + pair(layout.cell_height_px, layout.cell_width_px) + "\x1b[8;" + pair(layout.rows, layout.cols));
    pt_surface_destroy(&s);
}

static void focusReporting()
{
    auto s = openSurface();
    pt_focus_result result{1, {1, 2, 3}, 3};
    assert(pt_surface_set_focused(nullptr, 1, 1, &result) == PT_INVALID_ARG && !result.changed && !result.report_len);
    assert(pt_surface_set_focused(s, 1, 1, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_set_focused(s, 2, 1, &result) == PT_INVALID_ARG);
    assert(pt_surface_set_focused(s, 1, 2, &result) == PT_INVALID_ARG);
    assert(write(s, std::string(60, '\n')) == PT_OK);
    pt_changed_flags changed;
    assert(pt_surface_scroll_to(s, 3, &changed) == PT_OK);
    constexpr pt_changed_flags edge = PT_CHANGED_STATE | PT_CHANGED_CURSOR | PT_CHANGED_FRAME;
    auto focus = [&](bool focused, pt_changed_flags expectedChanges, std::string_view expected, bool allowReport = true) {
        auto revision = stateOf(s).revision;
        result = {1, {1, 2, 3}, 3};
        assert(pt_surface_set_focused(s, focused, allowReport, &result) == PT_OK);
        assert(result.changed == expectedChanges);
        assert(std::string_view(reinterpret_cast<char*>(result.report), result.report_len) == expected);
        if (expected.empty()) assert(!result.report[0] && !result.report[1] && !result.report[2]);
        assert(stateOf(s).revision == revision + (expectedChanges != 0) && stateOf(s).scroll_offset == 3);
    };
    focus(false, 0, "");
    focus(true, edge, "");
    assert(replies(s, "\x1b[?1004h\x1b[?1004h").empty());
    focus(true, 0, "");
    focus(false, edge, "\x1b[O");
    focus(false, 0, "");
    focus(true, edge, "\x1b[I");
    focus(false, edge, "", false);
    focus(false, 0, "");
    focus(true, edge, "", false);
    assert(replies(s, "\x1b[?1004l").empty());
    focus(false, edge, "");
    assert(write(s, "\x1b[?2026h") == PT_OK);
    focus(true, PT_CHANGED_CURSOR | PT_CHANGED_STATE, "");
    pt_surface_destroy(&s);
}

static void compositionCommits()
{
    auto s = openSurface();
    pt_focus_result focus{};
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
    auto commit = [&](std::wstring_view text, std::string_view expected) {
        pt_composition_edit edit{0, units(text), nullptr, uint32_t(text.size())};
        pt_composition_result result{};
        auto before = stateOf(s);
        assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == PT_BUFFER_TOO_SMALL);
        assert(result.written == expected.size() && !result.changed && stateOf(s).revision == before.revision);
        uint8_t bytes[64];
        assert(pt_surface_apply_composition(s, &edit, bytes, expected.size(), &result) == PT_OK);
        assert(std::string_view(reinterpret_cast<char*>(bytes), result.written) == expected);
        pt_write_result replies{};
        assert(pt_surface_drain_replies(s, nullptr, 0, &replies) == PT_OK && !replies.reply_remaining);
        assert(rowText(s, 0).empty());
    };
    auto exercise = [&] {
        commit(L"a", "a");
        commit(L" ", " ");
        commit(L"日本한😀", "日本한😀");
        commit(L"日本한😀", "日本한😀");
    };
    assert(write(s, "\x1b[?2004h") == PT_OK);
    exercise();
    assert(write(s, "\x1b[>4;2m") == PT_OK && (stateOf(s).input_modes & PT_MODIFY_OTHER_KEYS_2));
    exercise();
    assert(write(s, "\x1b[>4;0m\x1b[?9001h") == PT_OK && (stateOf(s).input_modes & PT_WIN32_INPUT));
    exercise();
    for (uint32_t flags = 1; flags <= 31; ++flags) {
        assert(write(s, "\x1b[=" + std::to_string(flags) + "u") == PT_OK && stateOf(s).kitty_keyboard_flags == flags);
        exercise();
    }
    pt_surface_destroy(&s);
}

static void compositionEdits()
{
    pt_config config{8, 2};
    auto s = openSurface(&config);
    assert(write(s, "1\r\n2\r\n3\r\n4") == PT_OK);
    pt_changed_flags changed{};
    auto scroll = [&] {
        assert(pt_surface_scroll_to(s, 0, &changed) == PT_OK && !stateOf(s).viewport_active);
    };
    scroll();
    auto next = preview(L"");
    pt_composition_edit edit{.next = &next};
    pt_composition_result result{};
    uint8_t bytes[8]{};
    auto apply = [&](pt_status expected = PT_OK, size_t cap = 8) {
        auto before = stateOf(s);
        assert(pt_surface_apply_composition(s, &edit, bytes, cap, &result) == expected);
        if (expected != PT_OK) {
            auto after = stateOf(s);
            assert(before.revision == after.revision && before.scroll_offset == after.scroll_offset && !result.changed);
            if (expected != PT_BUFFER_TOO_SMALL) assert(!result.written);
        }
    };
    apply(PT_INVALID_STATE);
    pt_focus_result focus{};
    assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
    apply();
    assert(!result.written && (result.changed & PT_CHANGED_FRAME) && !stateOf(s).viewport_active);
    auto empty = result.preedit_revision;
    next = preview(L"한");
    apply();
    assert(result.preedit_revision != empty && !result.written && (result.changed & PT_CHANGED_SCROLLBAR));
    assert(stateOf(s).viewport_active);
    scroll();
    next = preview(L"한ㄱ");
    apply();
    assert(!result.written && (result.changed & PT_CHANGED_FRAME) && !stateOf(s).viewport_active);
    edit.commit = units(L"한");
    edit.commit_length = 1;
    next = preview(L"ㄱ");
    apply(PT_BUFFER_TOO_SMALL, 2);
    assert(result.written == 3 && !bytes[0]);
    constexpr uint16_t invalid[]{0, 9, 13, 27, 31, 127, 128, 155, 159, 0xd800, 0xdc00};
    for (auto bad : invalid) {
        next = preview(L"ㄱ");
        edit.commit = &bad;
        apply(PT_INVALID_ARG);
        edit.commit = units(L"한");
        next.text = &bad;
        apply(PT_INVALID_ARG);
    }
    next = preview(L"😀");
    next.selection_start = 1;
    apply(PT_INVALID_ARG);
    next.selection_start = 0;
    next.selection_end = 3;
    apply(PT_INVALID_ARG);
    next.selection_end = 2;
    next.interim = 1;
    apply(PT_INVALID_ARG);
    next.interim = 0;
    next.clause_count = 1;
    apply(PT_INVALID_ARG);
    for (pt_preedit_clause bad : {pt_preedit_clause{0, 1}, {1, 2}, {0, 3}, {2, 0}, {0, 2, 6}}) {
        next.clauses = &bad;
        apply(PT_INVALID_ARG);
    }
    assert(!bytes[0] && !stateOf(s).viewport_active);
    next = preview(L"ㄱ");
    apply();
    assert(result.written == 3 && std::string_view(reinterpret_cast<char*>(bytes), 3) == "한");
    assert((result.changed & PT_CHANGED_FRAME) && stateOf(s).viewport_active);
    scroll();
    edit = {};
    apply();
    assert(!result.written && (result.changed & PT_CHANGED_FRAME) && !stateOf(s).viewport_active);
    apply();
    assert(!result.written && !result.changed);
    pt_surface_destroy(&s);
}

static void compositionLifetime()
{
    auto s = openSurface();
    pt_target* target{};
    assert(pt_target_create(PT_TARGET_OFFSCREEN, PT_DRIVER_WARP, &target) == PT_OK);
    pt_focus_result focus{};
    auto next = preview(L"語");
    pt_composition_edit edit{.next = &next};
    pt_composition_result result{};
    pt_changed_flags flags{};
    auto start = [&] {
        assert(pt_surface_set_focused(s, 1, 0, &focus) == PT_OK);
        assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == PT_OK);
        auto frame = draw(target, s, 0, PT_FRAME_DRAWN);
        assert(frame.text.revision == frame.state.revision && (frame.text.flags & PT_TEXT_PREEDIT_ACTIVE));
        assert(frame.text.preedit_revision == result.preedit_revision && frame.text.reset_epoch == edit.reset_epoch);
    };
    auto retired = [&](pt_status expected) {
        auto frame = draw(target, s, 0, PT_FRAME_DRAWN);
        assert(!(frame.text.flags & PT_TEXT_PREEDIT_ACTIVE));
        assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == expected);
        assert(!result.changed && !result.written && stateOf(s).revision == frame.state.revision);
    };
    start();
    assert(pt_surface_set_focused(s, 0, 0, &focus) == PT_OK && (focus.changed & PT_CHANGED_FRAME));
    retired(PT_INVALID_STATE);
    start();
    for (bool inBand : {false, true}) {
        if (inBand) {
            std::thread worker([&] {
                assert(write(s, "\x1b", nullptr, nullptr, 0, &flags) == PT_OK && !(flags & PT_CHANGED_INPUT_RESET));
                assert(write(s, "c", nullptr, nullptr, 0, &flags) == PT_OK);
            });
            worker.join();
        } else assert(pt_surface_reset(s, &flags) == PT_OK);
        assert((flags & PT_CHANGED_INPUT_RESET) && (flags & PT_CHANGED_FRAME));
        retired(PT_CANCELLED);
        auto previous = edit.reset_epoch;
        assert(pt_surface_get_reset_epoch(s, &edit.reset_epoch) == PT_OK && edit.reset_epoch == previous + 1);
        start();
    }
    for (auto reason : {PT_END_EOF, PT_END_CANCEL}) {
        assert(pt_surface_end(s, reason, &flags) == PT_OK && (flags & PT_CHANGED_FRAME));
        retired(PT_INVALID_STATE);
        assert(pt_surface_reset(s, &flags) == PT_OK);
        assert(pt_surface_get_reset_epoch(s, &edit.reset_epoch) == PT_OK);
        start();
    }
    std::string flood;
    for (int i = 0; i < 12000; ++i) flood += "\x1b[6n";
    pt_write_result replies{};
    assert(write(s, flood, &replies) == PT_FAULTED);
    uint64_t faultEpoch{};
    assert(pt_surface_get_reset_epoch(s, &faultEpoch) == PT_FAULTED && faultEpoch == edit.reset_epoch);
    assert(pt_surface_apply_composition(s, &edit, nullptr, 0, &result) == PT_FAULTED);
    pt_target_destroy(&target);
    pt_surface_destroy(&s);
}

static void layout()
{
    auto s = openSurface();
    auto before = stateOf(s);
    pt_layout_result layout{};
    auto& flags = layout.changed;
    pt_viewport vp{before.cell_width_px * 11 + 1, before.cell_height_px * 4 + 1, 1, 1};
    assert(pt_surface_set_viewport(nullptr, &vp, nullptr) == PT_INVALID_ARG);
    assert(pt_surface_set_viewport(s, nullptr, nullptr) == PT_INVALID_ARG);
    for (auto invalid : {pt_viewport{0, 1, 1, 1}, {1, 0, 1, 1}, {16385, 1, 1, 1}, {1, 16385, 1, 1},
                         {1, 1, NAN, 1}, {1, 1, 1, INFINITY}, {1, 1, 0, 1}, {1, 1, 1, -1}, {1, 1, 17, 1}})
        assert(pt_surface_set_viewport(s, &invalid, nullptr) == PT_INVALID_ARG);
    assert(stateOf(s).revision == before.revision);
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && (flags & PT_CHANGED_GRID_SIZE));
    auto first = stateOf(s);
    assert(first.cols == 11 && first.rows == 4 && first.revision > before.revision);
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && !flags && stateOf(s).revision == first.revision);
    assert(write(s, "\x1b[?2026h", nullptr, nullptr, 0, &flags) == PT_OK);
    assert((flags & PT_CHANGED_STATE) && !(flags & PT_CHANGED_FRAME));
    vp.scale_x = 2;
    assert(pt_surface_set_viewport(s, &vp, &layout) == PT_OK && (flags & PT_CHANGED_CELL_SIZE));
    auto scaled = stateOf(s);
    assert(scaled.cell_width_px > first.cell_width_px && scaled.cell_height_px == first.cell_height_px);
    assert(scaled.cols == vp.width_px / scaled.cell_width_px && scaled.rows == first.rows);
    assert(scaled.render_hold && !(flags & PT_CHANGED_FRAME) && (flags & PT_CHANGED_STATE));
    assert(write(s, "\x1b[?2026l", nullptr, nullptr, 0, &flags) == PT_OK && (flags & PT_CHANGED_FRAME));
    assert(!stateOf(s).render_hold);
    vp = {1, 1, 2, 2};
    assert(pt_surface_set_viewport(s, &vp, nullptr) == PT_OK);
    auto tiny = stateOf(s);
    assert(tiny.cols == 1 && tiny.rows == 1 && tiny.cell_height_px > first.cell_height_px);
    assert(pt_surface_resize(s, 1, 1, 0, 0, &flags) == PT_OK && !(flags & PT_CHANGED_CELL_SIZE));
    assert(stateOf(s).cell_width_px == tiny.cell_width_px && stateOf(s).cell_height_px == tiny.cell_height_px);
    assert(pt_surface_resize(s, 1, 1, 5, 6, &flags) == PT_OK);
    assert(flags == (PT_CHANGED_FRAME | PT_CHANGED_STATE | PT_CHANGED_CELL_SIZE));
    pt_surface_destroy(&s);
}

int wmain()
{
    kittySnapshot(); // Snapshot encoding can be the first use of Ghostty.
    layout();
    sizeReports();
    focusReporting();
    compositionCommits();
    compositionEdits();
    compositionLifetime();
    reflow();
    enableScrollbackDuringReflow();
    renderTests();
    lifecycle();
    snapshotEncoding();
    snapshotHandoff();
    snapshotChunkBoundaries();
    snapshotReflow();
    snapshotScrollbackPolicy();
    snapshotFailures();
    splitStream();
    orderedReplies();
    kittyPng();
    kittyMultipart();
    kittyLifecycle();
    kittyQuietReplies();
    kittyApartments();
    kittyInvalidPng();
    kittyUploadLimits();
    kittyStorage();
    kittySnapshotContinuation();
    gridAndModes();
    relativeScroll();
    wheelScroll();
    mouseModes();
    mouseChords();
    legacyMouse();
    mouseInvalidation();
    mouseOwnership();
    appWheel();
    scrollRequestCarry();
    legacyWheelCarry();
    alternateWheel();
    x10WheelFiltering();
    wheelOwnership();
    programClipboard();
    mixedClipboardProtocols();
    programClipboardValidation();
    programClipboardLifetime();
    programClipboardRestore();
    programClipboardOrdering();
    copySelection();
    pointerClipboard();
    linearSelection();
    repeatClicks();
    rectangles();
    pressGuards();
    wheelBeforeDrag();
    wheelDuringDrag();
    wheelLimits();
    onePixelPanel();
    dragAutoscroll();
    tickAfterScrollLimit();
    autoscrollReconciliation();
    pointerContracts();
    interactionPhases();
    scrollback();
    validateAppearance();
    invalidInput();
    inactiveInput();
    scrollOnInput();
    userInput();
    keyboardProtocols();
    restoredAutoRepeat();
    repeatAndAltNumpad();
    legacyModes();
    composedText();
    win32Text();
    altGr();
    paste();
    resetReplies();
    puts("Terminal surface tests passed.");
}
