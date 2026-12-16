#include "Ipc.h"
#include "MouseGesture.h"

#include <array>
#include <fstream>
#include <future>
#include <iostream>

using namespace yequ;

namespace
{
    void Check(bool value, const char* message)
    {
        if (!value) throw std::runtime_error(message);
    }

    std::string ReadFixture(const std::filesystem::path& path)
    {
        std::ifstream file(path);
        std::string hex;
        file >> hex;
        Check(hex.size() >= 8 && hex.size() % 2 == 0, "missing or invalid golden fixture");
        std::string result;
        for (size_t index = 0; index < hex.size(); index += 2)
            result.push_back(static_cast<char>(std::stoi(hex.substr(index, 2), nullptr, 16)));
        return result;
    }

    void GoldenFrames(const std::filesystem::path& fixtures)
    {
        for (const auto& [file, type] : { std::pair{ L"hello.hex", L"hello" },
            std::pair{ L"clipboard-changed.hex", L"clipboard.changed" },
            std::pair{ L"activation-utf8.hex", L"activate" },
            std::pair{ L"gesture-started.hex", L"input.gesture.started" },
            std::pair{ L"gesture-released.hex", L"input.gesture.ended" },
            std::pair{ L"input-replace.hex", L"input.replace" },
            std::pair{ L"input-snapshot.hex", L"ok" } })
        {
            const auto frame = ReadFixture(fixtures / file);
            Check(DecodeLength(std::span<const char, 4>(frame.data(), 4)) == frame.size() - 4, "wrong fixture header");
            const auto body = std::string_view(frame).substr(4);
            const auto envelope = ParseJson(body);
            Check(ValidEnvelope(envelope) && Field(envelope, L"type") == type, "wrong fixture envelope");
            Check(EncodeFrame(body) == frame, "fixture framing mismatch");
            const auto payload = envelope.GetNamedObject(L"payload");
            const auto message = Field(envelope, L"type");
            if (message == L"activate")
                Check(Field(payload, L"command") == L"\u622a\u5c4f", "UTF-8 payload mismatch");
            if (message == L"input.gesture.started")
            {
                const auto point = payload.GetNamedObject(L"point");
                Check(payload.GetNamedNumber(L"generation") == 17 && point.GetNamedNumber(L"x") == -1280 &&
                    point.GetNamedNumber(L"y") == -32 && payload.GetNamedObject(L"target").GetNamedNumber(L"processId") == 4321,
                    "mouse start data");
            }
            if (message == L"input.gesture.ended")
                Check(payload.GetNamedNumber(L"generation") == 17 && Field(payload, L"reason") == L"released" &&
                    payload.GetNamedObject(L"point").GetNamedNumber(L"x") == -1200, "mouse release data");
            if (message == L"input.replace")
                Check(Field(envelope, L"id") == L"replace-1" && payload.GetNamedNumber(L"revision") == 8 &&
                    payload.GetNamedObject(L"mouseHold").GetNamedNumber(L"holdMilliseconds") == 350 &&
                    payload.GetNamedArray(L"hotkeys").GetObjectAt(0).GetNamedNumber(L"virtualKey") == VK_SPACE,
                    "replacement data");
            if (message == L"ok")
                Check(Field(envelope, L"replyTo") == L"snapshot-1" && payload.GetNamedNumber(L"revision") == 8 &&
                    payload.GetNamedBoolean(L"mouseHoldEnabled") && !payload.GetNamedBoolean(L"recording") &&
                    payload.GetNamedNumber(L"generation") == 17, "snapshot data");
        }
        Check(EncodeFrame(std::string(MaximumFrameSize, ' ')).size() == MaximumFrameSize + 4, "maximum length");
        for (const DWORD size : { DWORD{0}, MaximumFrameSize + 1 })
        {
            bool rejected = false;
            try { (void)EncodeFrame(std::string(size, ' ')); }
            catch (const std::invalid_argument&) { rejected = true; }
            Check(rejected, "invalid length accepted");
        }
    }

    void Gestures()
    {
        KeyboardGestureState state;
        const auto key = [&](unsigned vk, bool press, bool injected = false, bool recording = false)
        {
            return state.Process(vk, press, injected, true, true, recording);
        };

        Check(!key(VK_LWIN, true).suppress, "Win-down must pass");
        Check(!key(VK_LWIN, true).suppress, "Win repeat must pass");
        Check(!key('X', true, true).suppress, "injected input must pass");
        const auto bare = key(VK_LWIN, false);
        Check(bare.suppress && bare.maskWinRelease && bare.activate == Gesture::BareWin, "bare Win release");

        key(VK_RWIN, true);
        const auto first = key('V', true);
        Check(first.suppress && first.activate == Gesture::WinV, "Win+V activation");
        const auto repeat = key('V', true);
        Check(repeat.suppress && !repeat.activate, "Win+V repeat");
        Check(key('V', false).suppress, "consumed V-up");
        Check(key('V', true).activate == Gesture::WinV, "second Win+V chord");
        Check(key(VK_RWIN, false).maskWinRelease, "masked Win-up");
        Check(key('V', false).suppress, "consumed V-up after Win release");

        key(VK_LWIN, true);
        Check(!key('E', true).suppress, "unrelated chord must pass");
        Check(!key('E', false).suppress, "unrelated chord release must pass");
        Check(!key(VK_LWIN, false).suppress, "Win release after unrelated chord must pass");
        key(VK_LWIN, true);
        state.CancelCandidate();
        Check(!key(VK_LWIN, false, false, true).suppress, "recording must pass");

        // Typing rollover: previous non-modifier key still down when Win is pressed.
        key('A', true);
        Check(!key(VK_LWIN, true).suppress, "rollover Win-down must pass");
        Check(!key('A', false).suppress, "rollover prior key release must pass");
        const auto rollover = key(VK_LWIN, false);
        Check(rollover.suppress && rollover.maskWinRelease && rollover.activate == Gesture::BareWin,
            "typing rollover must still trigger bare Win");

        // Stuck Win key (e.g. missed keyup during Win+L / UAC) reconciled to physical up state.
        key(VK_LWIN, true);
        key('L', true);
        state.Reconcile([](unsigned) { return false; });
        const auto plainV = key('V', true);
        Check(!plainV.suppress && !plainV.activate, "plain V after reconciled stuck Win+L must not fire Win+V");
        key('V', false);
        Check(!key(VK_LWIN, true).suppress, "new bare Win down after reconcile");
        const auto afterStuckWin = key(VK_LWIN, false);
        Check(afterStuckWin.suppress && afterStuckWin.maskWinRelease && afterStuckWin.activate == Gesture::BareWin,
            "bare Win after reconciled stuck Win must still intercept");

        // Stuck non-Win modifier (e.g. VK_LMENU) reconciled to physical up state allows bare Win and Win+V.
        key(VK_LMENU, true);
        state.Reconcile([](unsigned) { return false; });
        key(VK_LWIN, true);
        const auto winVAfterAlt = key('V', true);
        Check(winVAfterAlt.suppress && winVAfterAlt.activate == Gesture::WinV,
            "Win+V after reconciled stuck Alt must work");
        Check(key(VK_LWIN, false).maskWinRelease, "masked Win release before missed V-up");
        // Missed 'V' up after Win released recovers on next key press.
        Check(!key('K', true).suppress, "next non-V key clears stale consumedV");
        key('K', false);
        Check(!key('V', true).suppress, "plain V after consumedV recovery passes");
        key('V', false);

        state.Reset();
        key(VK_LWIN, true);
        Check(key(VK_LWIN, false).activate == Gesture::BareWin, "Reset restores clean bare Win");
    }

    void MouseGestures()
    {
        MouseGestureState state;
        ULONGLONG now = 10'000;
        const Target target{ reinterpret_cast<HWND>(0x1234), 4321 };
        const auto sample = [&](MouseEvent event, POINT point = { -1280, -32 }, bool injected = false,
            bool eligible = true)
        {
            return state.Observe({ event, point, now }, injected, eligible ? std::optional(target) : std::nullopt);
        };
        const auto deadline = [&] { now += 350; return state.Advance(now, true); };

        Check(state.Phase() == MousePhase::Idle && !state.Generation(), "initial idle");
        sample(MouseEvent::Down);
        Check(state.Phase() == MousePhase::Pending, "eligible down waits");
        now += 349;
        Check(!state.Advance(now, true) && !sample(MouseEvent::Up) && !deadline(), "early release cancels silently");

        sample(MouseEvent::Down);
        Check(!state.Advance(now - 1, true), "monotonic deadline");
        sample(MouseEvent::Move, { -1272, -24 });
        const auto first = deadline();
        Check(first && first->generation != 0 && first->point.x == -1280 && first->point.y == -32 &&
            first->target.pid == target.pid && state.Phase() == MousePhase::Opening, "hold starts at anchor");
        state.Shown(first->generation + 1);
        Check(state.Phase() == MousePhase::Opening, "wrong generation cannot acknowledge");
        state.Shown(first->generation);
        state.Shown(first->generation);
        Check(state.Phase() == MousePhase::Active && state.Generation() == first->generation, "show acknowledgement");
        const auto released = sample(MouseEvent::Up, { -1250, 48 });
        Check(released && released->generation == first->generation && released->reason == MouseEndReason::Released &&
            released->point.x == -1250 && released->point.y == 48, "acknowledged hold releases at actual point");
        Check(!sample(MouseEvent::Up) && !state.Dismiss(first->generation), "duplicate completion is silent");

        sample(MouseEvent::Down);
        const auto opening = deadline();
        Check(opening && opening->generation > first->generation, "new generation");
        const auto unshown = sample(MouseEvent::Up);
        Check(unshown && unshown->reason == MouseEndReason::Cancelled &&
            unshown->generation == opening->generation, "release before acknowledgement cancels once");
        state.Shown(opening->generation);
        Check(state.Phase() == MousePhase::Idle && !state.Dismiss(opening->generation), "late overlay commands are inert");

        sample(MouseEvent::Down);
        sample(MouseEvent::Move, { -1280, -41 });
        sample(MouseEvent::Move);
        Check(!deadline() && state.Phase() == MousePhase::IgnoreUntilUp, "drag out and back stays disqualified");
        sample(MouseEvent::Up);

        sample(MouseEvent::Down, {}, true);
        Check(state.Phase() == MousePhase::Idle && !deadline(), "injected down is ignored");
        sample(MouseEvent::Down);
        sample(MouseEvent::Move, { 1000, 1000 }, true);
        sample(MouseEvent::Up, {}, true);
        const auto physical = deadline();
        Check(physical.has_value(), "injected move and up leave physical hold intact");
        const auto dismissed = state.Dismiss(physical->generation);
        Check(dismissed && dismissed->reason == MouseEndReason::Cancelled, "dismiss cancels live generation");
        Check(!state.Dismiss(physical->generation) && !sample(MouseEvent::Up), "dismiss finishes exactly once");

        const MouseHoldSettings settings{ 350, 8, true, { L"Game.exe" } };
        for (const bool eligible : { settings.Allows(true, L"editor.exe"), settings.Allows(false, L"game.EXE"),
            settings.Allows(false, L"") })
        {
            Check(!eligible, "fullscreen, excluded and unknown targets are ineligible");
            sample(MouseEvent::Down, {}, false, eligible);
            Check(!deadline() && state.Phase() == MousePhase::IgnoreUntilUp, "ineligible down cannot start");
            sample(MouseEvent::Up);
        }
        Check(settings.Allows(false, L"editor.exe") && MouseHoldSettings{ 350, 8, false, {} }.Allows(true, L""),
            "ordinary and explicitly allowed fullscreen targets");
        sample(MouseEvent::Down);
        now += 350;
        const auto due = state.Due(now);
        Check(due && due->hwnd == target.hwnd && !state.Advance(now, false), "target is rechecked at deadline");
        sample(MouseEvent::Up);

        sample(MouseEvent::Down);
        const auto current = deadline();
        Check(current.has_value(), "opening before reset");
        state.Shown(current->generation);
        const auto reset = state.Reset(true);
        Check(reset && reset->reason == MouseEndReason::Cancelled && !state.Reset(true), "reset cancels current hold once");
        sample(MouseEvent::Down);
        Check(!deadline() && state.Phase() == MousePhase::IgnoreUntilUp, "reset ignores held button until up");
        sample(MouseEvent::Up);
        sample(MouseEvent::Down);
        Check(deadline().has_value(), "new hold after reset can start");

        MouseObservationQueue queue;
        for (size_t index = 0; index < MouseObservationQueue::Capacity; ++index)
            Check(queue.Push({ MouseEvent::Move, {}, index }), "queue accepts capacity");
        Check(!queue.Push({ MouseEvent::Up, {}, now }) && queue.DiscardOnOverflow() && queue.Empty(),
            "overflow drops incomplete observation batch including the missing release");
        Check(state.Reset(false)->reason == MouseEndReason::Cancelled && !state.Generation(),
            "overflow with missing release cancels visible generation");
        Check(queue.Push({ MouseEvent::Down, {}, 1 }) && queue.Push({ MouseEvent::Up, {}, 2 }) &&
            queue.Pop()->event == MouseEvent::Down && queue.Pop()->event == MouseEvent::Up &&
            !queue.DiscardOnOverflow() && queue.Empty(), "queue recovers and preserves order");
    }

    void HotkeyRollback()
    {
        std::vector<int> live, removed;
        bool blocked = true;
        int original = 0;
        Hotkeys hotkeys([&](int id, unsigned modifiers, unsigned key) -> DWORD
        {
            if (blocked && modifiers == MOD_ALT && key == VK_SPACE) return ERROR_HOTKEY_ALREADY_REGISTERED;
            if (key == 'K') original = id;
            live.push_back(id);
            return ERROR_SUCCESS;
        }, [&](int id) { std::erase(live, id); removed.push_back(id); });

        hotkeys.Replace({ { L"old", MOD_CONTROL, 'K' } }, L"bare", {}, false);
        bool conflict = false;
        try
        {
            hotkeys.Replace({ { L"new", MOD_CONTROL, 'J' }, { L"yanzi.search", MOD_ALT, VK_SPACE } }, {}, {}, true);
        }
        catch (const std::runtime_error& error)
        {
            conflict = std::string_view(error.what()).find("Alt+Space") != std::string_view::npos;
        }
        Check(conflict && live == std::vector{ original } && removed.size() == 1 &&
            hotkeys.Pressed(original) == L"old" && hotkeys.BareWinEnabled(), "failed Alt+Space rolls back whole hotkey batch");

        blocked = false;
        hotkeys.Replace({ { L"yanzi.search", MOD_ALT, VK_SPACE } }, {}, {}, false);
        Check(live.size() == 1 && hotkeys.Pressed(live.front()) == L"yanzi.search" && hotkeys.Pressed(original).empty() &&
            !hotkeys.BareWinEnabled(), "Alt+Space can be registered after the conflict clears");
    }

    PipeIdentity PrivatePipe(std::wstring_view suffix)
    {
        DWORD session;
        Check(ProcessIdToSessionId(GetCurrentProcessId(), &session) != FALSE, "test session");
        return { UserSid(), session, L"YequToolCollection.Runner.Tests." + std::to_wstring(GetCurrentProcessId()) +
            L"." + std::wstring(suffix) };
    }

    Handle Connect(const std::wstring& name, bool messageMode)
    {
        const auto path = PipePath(name);
        const auto end = GetTickCount64() + 2000;
        while (GetTickCount64() < end)
        {
            Handle pipe(CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED, nullptr));
            if (pipe)
            {
                if (messageMode)
                {
                    DWORD mode = PIPE_READMODE_MESSAGE;
                    Check(SetNamedPipeHandleState(pipe.get(), &mode, nullptr, nullptr) != FALSE, "set client message mode");
                }
                return pipe;
            }
            Sleep(2);
        }
        throw std::runtime_error("connect to test pipe");
    }

    void Control()
    {
        const auto identity = PrivatePipe(L"Control");
        std::atomic<bool> authorized = false;
        std::promise<std::string> delivered;
        auto result = delivered.get_future();
        ControlServer server(identity, [&](DWORD pid) { return authorized && pid == GetCurrentProcessId(); },
            [&](DWORD, std::string bytes) { if (!bytes.empty()) delivered.set_value(std::move(bytes)); });
        const auto name = identity.name + L".Control.v1";
        {
            auto denied = Connect(name, false);
            PipeIo reader(denied.get(), nullptr, GetTickCount64() + 1000);
            std::array<char, 1> buffer{};
            Check(!reader.ReadExact(buffer), "unauthorized control client was kept connected");
        }

        authorized = true;
        auto pipe = Connect(name, false);
        const auto body = Utf8(Envelope(L"ping", nullptr, L"sample").Stringify());
        const auto frame = EncodeFrame(body);
        PipeIo io(pipe.get(), nullptr, GetTickCount64() + 2000);
        for (const char& byte : frame)
            Check(io.WriteExact(std::string_view(&byte, 1)), "fragmented control write");
        Check(result.wait_for(std::chrono::seconds(2)) == std::future_status::ready, "control receive deadline");
        Check(result.get() == body, "control body mismatch");
        Check(server.Send(GetCurrentProcessId(), Envelope(L"pong", nullptr, {}, L"sample")), "queue reply");
        std::array<char, 4> prefix{};
        Check(io.ReadExact(prefix), "receive control length");
        std::string reply(DecodeLength(prefix), '\0');
        Check(io.ReadExact(reply), "receive control body");
        const auto parsed = ParseJson(reply);
        Check(Field(parsed, L"type") == L"pong" && Field(parsed, L"replyTo") == L"sample", "control reply");
    }

    bool Acknowledged(const PipeIo& io)
    {
        std::array<char, 1> reply{};
        DWORD read;
        return io.ReadMessage(reply, read) && read == 1 && reply[0] == 1;
    }

    void LegacyActivation()
    {
        const auto identity = PrivatePipe(L"Legacy");
        std::promise<Activation> forwarded;
        auto result = forwarded.get_future();
        auto server = StartLegacyActivation(identity, [&](Activation activation)
        {
            forwarded.set_value(std::move(activation));
        });
        {
            auto pipe = Connect(identity.name, true);
            PipeIo io(pipe.get(), nullptr, GetTickCount64() + 2000);
            Check(io.WriteMessage(std::string(8193, ' ')) && !Acknowledged(io), "oversized activation acknowledged");
        }
        auto pipe = Connect(identity.name, true);
        PipeIo io(pipe.get(), nullptr, GetTickCount64() + 2000);
        Check(io.WriteMessage(R"({"Kind":"ActivateModule","ModuleId":"screenshot","Command":"capture"})") &&
            Acknowledged(io), "activation acknowledgement");
        pipe.reset();
        Check(result.wait_for(std::chrono::seconds(1)) == std::future_status::ready, "activation dispatch");
        Check(result.get().module == L"screenshot", "wrong activation module");
    }

    void ShellBridge(bool alias)
    {
        const auto identity = PrivatePipe(alias ? L"Alias" : L"StartMenu");
        std::promise<std::pair<std::wstring, std::wstring>> forwarded;
        auto result = forwarded.get_future();
        auto server = StartStartMenuBridge(identity, identity.name, alias, [] { return true; },
            [&](std::wstring kind, std::wstring path)
            {
                forwarded.set_value({ std::move(kind), std::move(path) });
                return true;
            });
        if (alias)
        {
            auto optional = StartStartMenuBridge(identity, identity.name, true, [] { return false; },
                [](std::wstring, std::wstring) { return false; });
        }
        auto pipe = Connect(identity.name, true);
        PipeIo io(pipe.get(), nullptr, GetTickCount64() + 1000);
        if (alias)
        {
            Check(io.WriteMessage("SHELL_OPEN") && Acknowledged(io), "shell acknowledgement");
            Check(result.wait_for(std::chrono::milliseconds(0)) == std::future_status::timeout, "dispatched before confirmation");
            Check(io.WriteMessage(std::string_view("\1", 1)), "send shell confirmation");
        }
        else Check(io.WriteMessage("PIN_TILE\nQzpcVGVzdC5sbms=") && Acknowledged(io), "pin-tile acknowledgement");
        Check(result.wait_for(std::chrono::seconds(1)) == std::future_status::ready, "shell dispatch");
        const auto [kind, path] = result.get();
        Check(alias ? kind == L"Open" && path.empty() : kind == L"PinTile" && path == L"C:\\Test.lnk", "shell request data");
    }

    int SupervisorChild(std::wstring_view prefix)
    {
        const std::wstring name(prefix);
        Handle ready(OpenEventW(EVENT_MODIFY_STATE, FALSE, (name + L".ready").c_str()));
        Handle stop(OpenEventW(SYNCHRONIZE, FALSE, (name + L".stop").c_str()));
        if (!ready || !stop || !SetEvent(ready.get())) return 1;
        return WaitForSingleObject(stop.get(), 5000) == WAIT_OBJECT_0 ? 0 : 1;
    }

    void Supervision()
    {
        const auto prefix = L"Local\\" + PrivatePipe(L"Supervisor").name;
        Handle ready(CreateEventW(nullptr, TRUE, FALSE, (prefix + L".ready").c_str()));
        Handle stop(CreateEventW(nullptr, TRUE, FALSE, (prefix + L".stop").c_str()));
        Check(ready && stop, "supervisor test events");
        ChildSupervisor child(ExecutablePath(), prefix);
        child.Tick();
        Check(child.Pid() != 0 && WaitForSingleObject(ready.get(), 2000) == WAIT_OBJECT_0,
            "supervisor did not launch its child");
        const auto firstPid = child.Pid();
        child.Ready();
        child.Recycle();
        child.Tick();
        Check(child.Pid() == 0, "supervisor skipped restart backoff");
        ResetEvent(ready.get());
        Sleep(550);
        child.Tick();
        Check(child.Pid() != 0 && child.Pid() != firstPid && WaitForSingleObject(ready.get(), 2000) == WAIT_OBJECT_0,
            "supervisor did not replace its child");
        SetEvent(stop.get());
        child.Stop();
        Check(child.Pid() == 0, "supervisor did not clear its child after shutdown");
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc == 6 && std::wstring_view(argv[1]) == L"--runner-child")
        return SupervisorChild(argv[5]);
    try
    {
        Check(argc == 2, "expected fixture directory");
        winrt::init_apartment();
        GoldenFrames(argv[1]);
        Gestures();
        MouseGestures();
        HotkeyRollback();
        Control();
        LegacyActivation();
        ShellBridge(false);
        ShellBridge(true);
        Supervision();
        winrt::uninit_apartment();
        std::cout << "Passed 9 Runner test groups: golden frames, keyboard gestures, mouse gestures, hotkey rollback, "
            "control, legacy activation, Start Menu, alias, supervision.\n";
        return 0;
    }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; }
    catch (const winrt::hresult_error& error) { std::wcerr << error.message().c_str() << L'\n'; }
    return 1;
}
