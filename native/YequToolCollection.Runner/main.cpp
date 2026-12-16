#include "Ipc.h"
#include "MouseGesture.h"
#include <wtsapi32.h>
#include <cmath>
#include <set>

namespace yequ
{
    namespace
    {
        constexpr UINT_PTR Timer = 1, MouseTimer = 2;
        constexpr ULONGLONG PingInterval = 5000;
        constexpr size_t MaxItems = 128;

        unsigned Integer(const Json& json, std::wstring_view name, unsigned maximum)
        {
            const double number = json.GetNamedNumber(name);
            if (number < 0 || number > maximum || std::trunc(number) != number)
                throw std::invalid_argument("Invalid wire integer.");
            return static_cast<unsigned>(number);
        }

        std::uint64_t WireInteger(const json::IJsonValue& value)
        {
            const double number = value.GetNumber();
            if (number < 0 || number > MaxWireInteger || std::trunc(number) != number)
                throw std::invalid_argument("Invalid wire integer.");
            return static_cast<std::uint64_t>(number);
        }

        Json PointPayload(POINT point)
        {
            Json body;
            body.SetNamedValue(L"x", Value::CreateNumberValue(point.x));
            body.SetNamedValue(L"y", Value::CreateNumberValue(point.y));
            return body;
        }

        bool Flag(const Json& json, std::wstring_view name, bool fallback = false)
        {
            return json.GetNamedBoolean(name, fallback);
        }

        Json ActivationPayload(const Activation& activation)
        {
            Json body;
            Set(body, L"kind", activation.kind);
            if (!activation.module.empty()) Set(body, L"moduleId", activation.module);
            if (!activation.command.empty()) Set(body, L"command", activation.command);
            return body;
        }

        Json TargetPayload(const Target& target)
        {
            Json body;
            body.SetNamedValue(L"handle", Value::CreateNumberValue(static_cast<double>(reinterpret_cast<INT_PTR>(target.hwnd))));
            Set(body, L"processId", target.pid);
            return body;
        }

        class Runner
        {
        public:
            Runner(const Instance& instance, const LaunchOptions& options, const std::filesystem::path& application)
                : taskbarCreated_(RegisterWindowMessageW(L"TaskbarCreated")), profile_(options.profile),
                  child_(application, options.profile),
                  windows_([this](HWND, UINT message, WPARAM wparam, LPARAM lparam) { return Message(message, wparam, lparam); }),
                  foreground_([this](DWORD pid) { return pid == child_.Pid(); }),
                  hotkeys_(windows_.input(), [this] { return foreground_.CurrentExternal(); }), clipboard_(windows_.input()),
                  tray_(windows_.broadcast()),
                  mouseHook_(windows_.input())
            {
                if (!taskbarCreated_) Win32Error("Register TaskbarCreated");
                control_ = std::make_unique<ControlServer>(instance,
                    [this](DWORD pid) { return child_.Pid() == pid; },
                    [this](DWORD pid, std::string bytes)
                    {
                        Queue([this, pid, bytes = std::move(bytes)] { Receive(pid, bytes); }, true);
                    });
                legacy_ = StartLegacyActivation(instance, [this](Activation activation)
                {
                    Queue([this, activation = std::move(activation)] { Activate(activation); });
                });

                const auto available = [this] { return shellAvailable_.load(); };
                const auto shellRequest = [this](std::wstring kind, std::wstring path)
                {
                    return Queue([this, kind = std::move(kind), path = std::move(path)]
                    {
                        if (!shellAvailable_) return;
                        Json body;
                        Set(body, L"kind", kind);
                        if (!path.empty()) Set(body, L"path", path);
                        child_.GrantForeground();
                        Send(L"startmenu.request", body);
                    });
                };
                startMenu_ = StartStartMenuBridge(instance, L"YequToolCollection.StartMenu." + std::to_wstring(instance.session),
                    false, available, shellRequest);
                alias_ = StartStartMenuBridge(instance, L"TileStart.Host", true, available, shellRequest);
                if (!options.background || options.activation.kind == L"ActivateModule") Activate(options.activation);
                wtsRegistered_ = WTSRegisterSessionNotification(windows_.broadcast(), NOTIFY_FOR_THIS_SESSION) != FALSE;
                if (!SetTimer(windows_.input(), Timer, 250, nullptr)) Win32Error("SetTimer");
                child_.Tick();
            }

            ~Runner()
            {
                closing_ = true;
                if (wtsRegistered_) WTSUnRegisterSessionNotification(windows_.broadcast());
                mouseHook_.Enable(false);
                KillTimer(windows_.input(), Timer);
                KillTimer(windows_.input(), MouseTimer);
                // Keep the transport alive during the child's graceful close.
                if (control_) Send(L"shutdown");
                if (alias_) alias_->Stop();
                if (startMenu_) startMenu_->Stop();
                if (legacy_) legacy_->Stop();
                child_.Stop();
                if (control_) control_->Stop();
            }

            int Run()
            {
                MSG message{};
                BOOL result;
                while ((result = GetMessageW(&message, nullptr, 0, 0)) > 0)
                {
                    TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
                if (result < 0) Win32Error("GetMessage");
                return static_cast<int>(message.wParam);
            }

        private:
            bool Queue(std::function<void()> action, bool control = false)
            {
                std::lock_guard lock(queueMutex_);
                if (closing_ || queue_.size() >= (control ? 256 : 128)) return false;
                if (queue_.empty() && !PostMessageW(windows_.input(), DispatchMessageId, 0, 0)) return false;
                queue_.push_back(std::move(action));
                return true;
            }

            void Dispatch()
            {
                std::deque<std::function<void()>> ready;
                {
                    std::lock_guard lock(queueMutex_);
                    ready.swap(queue_);
                }
                for (const auto& action : ready)
                {
                    if (closing_) break;
                    action();
                }
            }

            std::optional<LRESULT> Message(UINT message, WPARAM wparam, LPARAM lparam)
            {
                if (closing_) return std::nullopt;
                switch (message)
                {
                case DispatchMessageId: Dispatch(); return 0;
                case MouseObservationMessageId: DrainMouse(); return 0;
                case WM_HOTKEY: Trigger(hotkeys_.Pressed(static_cast<int>(wparam)), foreground_.Freeze()); return 0;
                case KeyboardMessageId: Trigger(hotkeys_.Pressed(static_cast<Gesture>(wparam)), foreground_.Freeze()); return 0;
                case WinVMessageId:
                    Trigger(hotkeys_.Pressed(Gesture::WinV), Target{ reinterpret_cast<HWND>(lparam), static_cast<DWORD>(wparam) });
                    return 0;
                case WM_CLIPBOARDUPDATE:
                    if (ready_)
                    {
                        Json body;
                        Set(body, L"sequence", ClipboardListener::Sequence());
                        Send(L"clipboard.changed", body);
                    }
                    return 0;
                case WM_TIMER:
                    if (wparam == Timer) Tick();
                    else if (wparam == MouseTimer) DrainMouse();
                    return 0;
                case WM_QUERYENDSESSION: return TRUE;
                case WM_ENDSESSION:
                    if (wparam) Quit();
                    return 0;
                case WM_CLOSE: Quit(); return 0;
                case WM_WTSSESSION_CHANGE:
                    switch (wparam)
                    {
                    case WTS_SESSION_LOCK:
                    case WTS_SESSION_UNLOCK:
                    case WTS_CONSOLE_CONNECT:
                    case WTS_CONSOLE_DISCONNECT:
                    case WTS_REMOTE_CONNECT:
                    case WTS_REMOTE_DISCONNECT:
                        hotkeys_.ResetGestureState();
                        break;
                    }
                    return 0;
                case TrayMessageId:
                    if (auto item = tray_.Handle(wparam, lparam))
                    {
                        if (item->pause)
                        {
                            Json body;
                            Set(body, L"moduleId", item->pause->first);
                            body.SetNamedValue(L"paused", Value::CreateBooleanValue(item->pause->second));
                            Send(L"module.pause", body);
                        }
                        else Activate(item->activation);
                    }
                    return 0;
                default:
                    if (taskbarCreated_ && message == taskbarCreated_) { tray_.Restore(); return 0; }
                    return std::nullopt;
                }
            }

            void Quit()
            {
                closing_ = true;
                shellAvailable_ = false;
                PostQuitMessage(0);
            }

            bool Send(std::wstring_view type, const Json& body = nullptr, std::wstring_view id = {},
                std::wstring_view replyTo = {})
            {
                return control_->Send(child_.Pid(), Envelope(type, body, id, replyTo));
            }

            void Activate(const Activation& activation)
            {
                if (activation.kind == L"Shutdown") { Quit(); return; }
                if (ready_)
                {
                    child_.GrantForeground();
                    if (Send(L"activate", ActivationPayload(activation))) return;
                }
                if (pendingActivation_.size() < MaxItems) pendingActivation_.push_back(activation);
            }

            void Trigger(const std::wstring& id, std::optional<Target> target)
            {
                if (id.empty() || !ready_) return;
                Json body;
                Set(body, L"id", id);
                if (target && foreground_.IsValid(*target)) body.SetNamedValue(L"target", TargetPayload(*target));
                child_.GrantForeground();
                Send(L"input.triggered", body);
            }

            bool MouseHoldEnabled() const { return mouseHold_.has_value() && !recording_; }

            Json InputState() const
            {
                Json body;
                if (inputRevision_) body.SetNamedValue(L"revision", Value::CreateNumberValue(static_cast<double>(*inputRevision_)));
                body.SetNamedValue(L"recording", Value::CreateBooleanValue(recording_));
                body.SetNamedValue(L"mouseHoldEnabled", Value::CreateBooleanValue(MouseHoldEnabled()));
                if (const auto generation = mouseState_.Generation())
                    body.SetNamedValue(L"generation", Value::CreateNumberValue(static_cast<double>(*generation)));
                return body;
            }

            void EndMouse(const std::optional<GestureEnd>& end)
            {
                if (!end || !ready_) return;
                Json body;
                body.SetNamedValue(L"generation", Value::CreateNumberValue(static_cast<double>(end->generation)));
                Set(body, L"reason", end->reason == MouseEndReason::Released ? L"released" : L"cancelled");
                body.SetNamedValue(L"point", PointPayload(end->point));
                if (!Send(L"input.gesture.ended", body)) mouseDeliveryFailed_ = true;
            }

            void SyncMouseTimer()
            {
                const bool pending = mouseState_.Phase() == MousePhase::Pending;
                if (pending && !mouseTimer_) mouseTimer_ = SetTimer(windows_.input(), MouseTimer, 15, nullptr) != 0;
                if (!pending && mouseTimer_)
                {
                    KillTimer(windows_.input(), MouseTimer);
                    mouseTimer_ = false;
                }
            }

            void ConfigureMouse()
            {
                mouseHook_.Enable(false);
                mouseHook_.Discard();
                mouseHook_.DiscardOnOverflow();
                EndMouse(mouseState_.Reset(mouseHook_.Held()));
                if (ready_ && MouseHoldEnabled()) mouseHook_.Enable(true);
                SyncMouseTimer();
            }

            void DrainMouse()
            {
                mouseHook_.BeginDrain();
                if (!ready_ || !MouseHoldEnabled() || mouseDeliveryFailed_) return;

                const auto discardOverflow = [&]
                {
                    if (!mouseHook_.DiscardOnOverflow()) return false;
                    EndMouse(mouseState_.Reset(mouseHook_.Held()));
                    return true;
                };
                const auto epoch = mouseHook_.Epoch();
                for (size_t count = 0; count < MouseObservationQueue::Capacity && !discardOverflow(); ++count)
                {
                    const auto sample = mouseHook_.Pop();
                    if (!sample) break;
                    if (sample->epoch != epoch) continue;
                    std::optional<Target> target;
                    if (sample->event == MouseEvent::Down && mouseState_.Phase() == MousePhase::Idle)
                        target = foreground_.MouseTarget(sample->foreground, *mouseHold_);
                    EndMouse(mouseState_.Observe(*sample, false, target, mouseHold_->holdMilliseconds,
                        mouseHold_->dragThresholdPixels));
                }

                if (!discardOverflow() && !mouseDeliveryFailed_ && mouseHook_.Empty())
                {
                    if (!mouseHook_.Held() && mouseState_.Phase() == MousePhase::IgnoreUntilUp)
                        mouseState_.Reset(false);
                    const auto now = GetTickCount64();
                    if (const auto expected = mouseState_.Due(now); expected && mouseHook_.Held())
                    {
                        const auto current = foreground_.MouseTarget(GetForegroundWindow(), *mouseHold_);
                        const bool sameTarget = current && current->hwnd == expected->hwnd && current->pid == expected->pid;
                        if (!discardOverflow() && mouseHook_.Empty() && mouseHook_.Held())
                        {
                            if (const auto start = mouseState_.Advance(now, sameTarget))
                            {
                                Json body;
                                body.SetNamedValue(L"generation", Value::CreateNumberValue(static_cast<double>(start->generation)));
                                body.SetNamedValue(L"point", PointPayload(start->point));
                                body.SetNamedValue(L"target", TargetPayload(start->target));
                                child_.GrantForeground();
                                if (!Send(L"input.gesture.started", body))
                                {
                                    mouseDeliveryFailed_ = true;
                                    mouseState_.Reset(mouseHook_.Held());
                                }
                            }
                        }
                    }
                }
                SyncMouseTimer();
            }

            void ResetPeer()
            {
                hello_ = ready_ = startMenuReady_ = false;
                shellAvailable_ = false;
                ping_.clear();
                hotkeys_.Clear();
                mouseHold_.reset();
                inputRevision_.reset();
                recording_ = mouseDeliveryFailed_ = false;
                ConfigureMouse();
                tray_.Replace({}, L"YequToolCollection");
            }

            void Recycle()
            {
                ResetPeer();
                child_.Recycle();
            }

            void Tick()
            {
                const auto previous = child_.Pid();
                child_.Tick();
                if (child_.Pid() != previous) ResetPeer();
                if (!child_.Pid()) return;
                auto now = GetTickCount64();
                if (!ready_)
                {
                    if (now - child_.StartedAt() >= 20'000) Recycle();
                    return;
                }
                DrainMouse();
                if (mouseDeliveryFailed_) { Recycle(); return; }
                if (now < nextPing_) return;
                if (!ping_.empty()) { Recycle(); return; }
                ping_ = L"ping-" + std::to_wstring(++nextPingId_);
                if (!Send(L"ping", nullptr, ping_)) { Recycle(); return; }
                nextPing_ = now + PingInterval;
            }

            void InputReplace(const Json& body)
            {
                const auto keys = body.GetNamedArray(L"hotkeys"), gestures = body.GetNamedArray(L"gestures");
                if (keys.Size() > MaxItems || gestures.Size() > 2)
                    throw std::invalid_argument("Too many input bindings.");
                std::vector<HotkeyBinding> bindings;
                std::set<std::wstring> ids;
                const auto readId = [&](const Json& item)
                {
                    auto id = Field(item, L"id");
                    if (id.empty() || id.size() > 128 || !ids.insert(id).second)
                        throw std::invalid_argument("Invalid or duplicate input binding ID.");
                    return id;
                };
                for (const auto& item : keys)
                {
                    const auto key = item.GetObject();
                    bindings.push_back({ readId(key), Integer(key, L"modifiers", 15),
                        Integer(key, L"virtualKey", 254) });
                }
                std::wstring bareWin, winV;
                for (const auto& item : gestures)
                {
                    const auto binding = item.GetObject();
                    auto id = readId(binding);
                    const auto gesture = Field(binding, L"gesture");
                    if (gesture == L"BareWin" && bareWin.empty()) bareWin = std::move(id);
                    else if (gesture == L"WinV" && winV.empty()) winV = std::move(id);
                    else throw std::invalid_argument("Invalid or duplicate shell gesture.");
                }
                const bool recording = Flag(body, L"recording");
                std::optional<std::uint64_t> revision;
                if (const auto value = body.TryLookup(L"revision"); value && value.ValueType() != json::JsonValueType::Null)
                    revision = WireInteger(value);

                std::optional<MouseHoldSettings> mouseHold;
                if (const auto value = body.TryLookup(L"mouseHold"); value && value.ValueType() != json::JsonValueType::Null)
                {
                    const auto config = value.GetObject();
                    if (Flag(config, L"enabled", true))
                    {
                        if (mouseHook_.Error() != ERROR_SUCCESS)
                            Win32Error("SetWindowsHookEx(mouse)", mouseHook_.Error());
                        mouseHold.emplace();
                        if (config.HasKey(L"holdMilliseconds"))
                            mouseHold->holdMilliseconds = Integer(config, L"holdMilliseconds", 10'000);
                        if (config.HasKey(L"dragThresholdPixels"))
                            mouseHold->dragThresholdPixels = Integer(config, L"dragThresholdPixels", 1024);
                        if (!mouseHold->holdMilliseconds)
                            throw std::invalid_argument("Mouse hold duration must be positive.");
                        mouseHold->excludeFullscreen = Flag(config, L"excludeFullscreen", true);
                        if (const auto list = config.TryLookup(L"excludedProcesses"); list && list.ValueType() != json::JsonValueType::Null)
                        {
                            const auto processes = list.GetArray();
                            if (processes.Size() > MaxItems) throw std::invalid_argument("Too many excluded processes.");
                            for (const auto& item : processes)
                            {
                                auto name = std::wstring(item.GetString());
                                if (name.empty() || name.size() > 255 || name.find_first_of(L"/\\:") != std::wstring::npos ||
                                    name.find(L'\0') != std::wstring::npos)
                                    throw std::invalid_argument("Expected an excluded executable basename.");
                                mouseHold->excludedProcesses.push_back(std::move(name));
                            }
                        }
                    }
                }

                hotkeys_.Replace(std::move(bindings), std::move(bareWin), std::move(winV), recording);
                mouseHold_ = std::move(mouseHold);
                inputRevision_ = revision;
                recording_ = recording;
                ConfigureMouse();
                shellAvailable_ = ready_ && startMenuReady_ && hotkeys_.BareWinEnabled();
            }

            void TrayReplace(const Json& body)
            {
                std::vector<TrayItem> items;
                const auto entries = body.GetNamedArray(L"items");
                if (entries.Size() > MaxItems) throw std::invalid_argument("Too many tray items.");
                for (const auto& entry : entries)
                {
                    const auto json = entry.GetObject();
                    TrayItem item{ Field(json, L"label"), {}, {}, Flag(json, L"enabled", true), Flag(json, L"checked") };
                    if (item.label.empty() || item.label.size() > 256) throw std::invalid_argument("Invalid tray label.");
                    if (json.HasKey(L"pause"))
                    {
                        const auto pause = json.GetNamedObject(L"pause");
                        auto module = Field(pause, L"moduleId");
                        if (module.empty()) throw std::invalid_argument("Invalid module pause.");
                        item.pause.emplace(std::move(module), pause.GetNamedBoolean(L"paused"));
                    }
                    else
                    {
                        const auto activation = json.GetNamedObject(L"activation");
                        item.activation = { Field(activation, L"kind"), Field(activation, L"moduleId"),
                            Field(activation, L"command") };
                        if (item.activation.kind != L"ActivateModule" || item.activation.module.empty() ||
                            item.activation.command.empty()) throw std::invalid_argument("Invalid tray activation.");
                    }
                    items.push_back(std::move(item));
                }
                TrayLabels labels;
                if (const auto text = body.GetNamedObject(L"labels", nullptr))
                {
                    labels.settings = Field(text, L"settings", labels.settings);
                    labels.about = Field(text, L"about", labels.about);
                    labels.exit = Field(text, L"exit", labels.exit);
                }
                tray_.Replace(std::move(items), Field(body, L"toolTip", L"YequToolCollection"), std::move(labels));
            }

            void Receive(DWORD pid, std::string_view bytes)
            {
                if (pid != child_.Pid()) return;
                if (bytes.empty()) { Recycle(); return; }
                std::wstring id;
                try
                {
                    const auto request = ParseJson(bytes);
                    if (!ValidEnvelope(request)) return;
                    const auto type = Field(request, L"type");
                    const auto reply = Field(request, L"replyTo");
                    if (type == L"pong" && !ping_.empty() && reply == ping_) { ping_.clear(); return; }
                    id = Field(request, L"id");
                    if (id.empty()) return;

                    Json result;
                    const auto body = request.GetNamedObject(L"payload", nullptr);
                    if (type == L"hello" && !hello_ && body && Field(body, L"role") == L"legacyHost" &&
                        Integer(body, L"processId", MAXDWORD) == pid)
                    {
                        hello_ = true;
                        Set(result, L"processId", GetCurrentProcessId());
                        Set(result, L"profileDirectory", profile_.native());
                    }
                    else if (!hello_) throw std::invalid_argument("Handshake required.");
                    else if (type == L"ping") { Send(L"pong", nullptr, {}, id); return; }
                    else if (type == L"ready" && body)
                    {
                        startMenuReady_ = Flag(body, L"startMenuAvailable");
                        ready_ = true;
                        child_.Ready();
                        nextPing_ = GetTickCount64() + PingInterval;
                        ping_.clear();
                        shellAvailable_ = startMenuReady_ && hotkeys_.BareWinEnabled();
                        if (!Send(L"ok", result, {}, id)) return;
                        ConfigureMouse();
                        auto pending = std::move(pendingActivation_);
                        pendingActivation_.clear();
                        for (const auto& item : pending) Activate(item);
                        return;
                    }
                    else if (type == L"input.replace" && body)
                    {
                        InputReplace(body);
                        result = InputState();
                    }
                    else if (type == L"input.snapshot")
                    {
                        DrainMouse();
                        result = InputState();
                    }
                    else if ((type == L"input.gesture.shown" || type == L"input.gesture.dismiss") && body)
                    {
                        const auto generation = WireInteger(body.GetNamedValue(L"generation"));
                        if (!generation) throw std::invalid_argument("Invalid gesture generation.");
                        DrainMouse();
                        if (type == L"input.gesture.dismiss") EndMouse(mouseState_.Dismiss(generation));
                        else if (mouseHook_.Held()) mouseState_.Shown(generation);
                    }
                    else if (type == L"tray.replace" && body) TrayReplace(body);
                    else if (type == L"foreground.freeze")
                    {
                        if (const auto target = foreground_.Freeze()) result.SetNamedValue(L"target", TargetPayload(*target));
                    }
                    else if (type == L"foreground.validate" && body)
                    {
                        const double hwnd = body.GetNamedNumber(L"handle");
                        if (std::abs(hwnd) > 9'007'199'254'740'991.0 || std::trunc(hwnd) != hwnd)
                            throw std::invalid_argument("Invalid window handle.");
                        const Target target{ reinterpret_cast<HWND>(static_cast<INT_PTR>(hwnd)),
                            Integer(body, L"processId", MAXDWORD) };
                        result.SetNamedValue(L"valid", Value::CreateBooleanValue(foreground_.IsValid(target)));
                    }
                    else if (type == L"shutdown")
                    {
                        Send(L"ok", result, {}, id);
                        Quit();
                        return;
                    }
                    else throw std::invalid_argument("Unsupported request.");
                    Send(L"ok", result, {}, id);
                }
                catch (const std::system_error& error)
                {
                    Reject(id, L"Runner Windows operation failed (" + std::to_wstring(error.code().value()) + L").");
                }
                catch (const std::runtime_error& error)
                {
                    Reject(id, Wide(error.what()));
                }
                catch (const std::invalid_argument& error)
                {
                    Reject(id, Wide(error.what()));
                }
                catch (...)
                {
                    Reject(id, L"Runner rejected the request.");
                }
            }

            void Reject(std::wstring_view id, std::wstring_view message)
            {
                if (id.empty()) return;
                Json error;
                Set(error, L"message", message);
                Send(L"error", error, {}, id);
            }

            // Windows can send creation messages before the runtime members are initialized.
            std::atomic_bool closing_ = false;
            std::atomic_bool shellAvailable_ = false;
            UINT taskbarCreated_ = 0;
            std::mutex queueMutex_;
            std::deque<std::function<void()>> queue_;
            std::vector<Activation> pendingActivation_;
            std::filesystem::path profile_;
            ChildSupervisor child_;
            MessageWindows windows_;
            Foreground foreground_;
            Hotkeys hotkeys_;
            ClipboardListener clipboard_;
            Tray tray_;
            MouseGestureHook mouseHook_;
            MouseGestureState mouseState_;
            std::optional<MouseHoldSettings> mouseHold_;
            std::optional<std::uint64_t> inputRevision_;
            bool mouseTimer_ = false, recording_ = false, mouseDeliveryFailed_ = false, wtsRegistered_ = false;
            std::unique_ptr<ControlServer> control_;
            std::unique_ptr<PipeServer> legacy_, startMenu_, alias_;
            bool hello_ = false, ready_ = false, startMenuReady_ = false;
            ULONGLONG nextPing_ = 0, nextPingId_ = 0;
            std::wstring ping_;
        };
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    using namespace yequ;
    int argc = 0;
    std::unique_ptr<wchar_t*, decltype(&LocalFree)> args(CommandLineToArgvW(GetCommandLineW(), &argc), LocalFree);
    if (!args) return 1;
    bool quiet = false;
    for (int index = 1; index < argc; ++index)
        if (std::wstring_view(args.get()[index]) == L"--quiet") quiet = true;

    try
    {
        winrt::init_apartment(winrt::apartment_type::single_threaded);
        struct Apartment { ~Apartment() { winrt::uninit_apartment(); } } apartment;
        const auto options = LaunchOptions::Parse(argc, args.get());
        const auto directory = std::filesystem::path(ExecutablePath()).parent_path();
        const auto legacyHost = directory / L"legacyHost" / L"YequToolCollection.exe";
        const auto uiHost = directory / L"UI" / L"YequToolCollection.UIHost.exe";
        const auto maintenance = directory / L"Maintenance" / L"YequToolCollection.Maintenance.exe";
        const bool winui = std::filesystem::exists(directory / L"UI") ||
            std::filesystem::exists(directory / L"Maintenance");
        if (options.maintenance)
        {
            const int result = RunMaintenance(options, winui ? maintenance : legacyHost);
            if (result != 10) return result;
        }
        Instance instance;
        if (!instance.primary)
            return ForwardActivation(instance, options.activation) ? 0 : 2;
        if (options.activation.kind == L"Shutdown") return 0;
        const auto& application = winui ? uiHost : legacyHost;
        if (!std::filesystem::is_regular_file(application))
            throw std::runtime_error(winui ? "The UI/YequToolCollection.UIHost.exe payload is missing." :
                "The legacyHost/YequToolCollection.exe payload is missing.");
        Runner runner(instance, options, application);
        return runner.Run();
    }
    catch (const winrt::hresult_error& error)
    {
        if (!quiet) MessageBoxW(nullptr, error.message().c_str(), L"YequToolCollection", MB_ICONERROR);
    }
    catch (const std::exception& error)
    {
        if (!quiet) MessageBoxA(nullptr, error.what(), "YequToolCollection", MB_ICONERROR);
    }
    return 1;
}
