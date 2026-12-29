// Windows Graphics Capture probe for the Playground HWND owned by TerminalPlayground.ps1.
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <iostream>
#include <mutex>
#include <sstream>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

struct Region {
    int left, top, width, height, panelWidth, cellWidth, cellHeight;

    // Classify every delivered frame, not just the frames sampled by UI Automation.
    // The unbound host is blue; a blank terminal (black/default background) is never legal.
    std::string classify(D3D11_MAPPED_SUBRESOURCE const& image) const
    {
        int host = 0, original = 0, alternate = 0, primary = 0, first = 0, liveA = 0, liveB = 0;
        int thumbTop = 0, thumbBottom = 0, thumbMiddle = 0;
        for (int y = 0; y < height; ++y) {
            auto row = reinterpret_cast<uint32_t const*>(static_cast<BYTE*>(image.pData) + image.RowPitch * y);
            for (int x = 0; x < width; ++x) {
                auto color = row[x] & 0xffffff;
                if (x >= panelWidth) {
                    // WinUI can composite the enabled thumb at partial opacity during a state transition.
                    if ((color >> 16) > 80 && ((color >> 8) & 255) < 80 && (color & 255) > 120) {
                        if (y < height / 3) ++thumbTop;
                        else if (y >= height * 2 / 3) ++thumbBottom;
                        else ++thumbMiddle;
                    }
                    continue;
                }
                switch (color) {
                case 0x234568: ++host; break;
                case 0x123456: ++original; break;
                case 0x12a25c:
                    if (y >= cellHeight || x >= 7 * cellWidth) throw std::runtime_error("misplaced alternate");
                    ++alternate;
                    break;
                case 0x2d6ee6:
                    if (y >= cellHeight || x < 7 * cellWidth || x >= 9 * cellWidth)
                        throw std::runtime_error("misplaced or duplicated first live marker");
                    ++liveA;
                    break;
                case 0xfcc02a:
                    if (y >= cellHeight || x < 9 * cellWidth || x >= 11 * cellWidth)
                        throw std::runtime_error("misplaced or duplicated second live marker");
                    ++liveB;
                    break;
                case 0x87321b: ++primary; break;
                case 0x812885:
                    if (y >= cellHeight || x >= 4 * cellWidth) throw std::runtime_error("misplaced first history line");
                    ++first;
                    break;
                }
            }
        }
        const bool thumb = thumbTop || thumbBottom || thumbMiddle;
        const int area = panelWidth * height;
        if (!thumb && !primary && !first) {
            if (original && !alternate && !host) return "baseline";
            if (host == area) return "waiting";
            const int cellArea = cellWidth * cellHeight;
            if (alternate && liveA >= cellArea && liveB >= cellArea && !original && !host) return "alternate";
        }
        if (primary > area / 4 && !alternate && !host && !thumbMiddle) {
            if (thumbBottom && !thumbTop && !first) return "primary";
            if (thumbTop && !thumbBottom && first) return "top";
        }
        std::ostringstream error;
        error << "invalid frame: host=" << host << '/' << area << " original=" << original
              << " alt/A/B=" << alternate << '/' << liveA << '/' << liveB << " primary/first=" << primary << '/' << first
              << " thumb(top/mid/bottom)=" << thumbTop << '/' << thumbMiddle << '/' << thumbBottom;
        throw std::runtime_error(error.str());
    }
};

struct Capture {
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Texture2D> staging;
    Region region;
    D3D11_BOX box{};
    std::mutex gate;
    bool closed = false;
    int samples = 0;
    std::string last;

    void frame(Direct3D11CaptureFramePool const& pool)
    {
        std::lock_guard lock(gate);
        if (closed) return;
        try {
            while (auto frame = pool.TryGetNextFrame()) {
                if (frame.ContentSize().Width < int(box.right) || frame.ContentSize().Height < int(box.bottom))
                    throw std::runtime_error("window resized during capture");
                auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
                com_ptr<ID3D11Texture2D> texture;
                check_hresult(access->GetInterface(IID_PPV_ARGS(texture.put())));
                context->CopySubresourceRegion(staging.get(), 0, 0, 0, 0, texture.get(), 0, &box);
                D3D11_MAPPED_SUBRESOURCE image{};
                check_hresult(context->Map(staging.get(), 0, D3D11_MAP_READ, 0, &image));
                std::string state;
                try { state = region.classify(image); }
                catch (...) {
                    context->Unmap(staging.get(), 0);
                    throw;
                }
                context->Unmap(staging.get(), 0);
                ++samples;
                if (state != last) {
                    std::cout << state << ' ' << frame.SystemRelativeTime().count() << ' ' << samples << std::endl;
                    last = state;
                }
            }
        } catch (std::exception const& error) {
            closed = true;
            std::cout << "error " << error.what() << std::endl;
        } catch (...) {
            closed = true;
            std::cout << "error " << to_string(to_message()) << std::endl;
        }
    }
};

int main(int argc, char** argv) try
{
    if (argc != 10) return 2;
    init_apartment();
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    auto hwnd = reinterpret_cast<HWND>(std::stoull(argv[1]));
    DWORD pid = 0;
    if (!GetWindowThreadProcessId(hwnd, &pid) || pid != std::stoul(argv[2])) throw std::runtime_error("wrong HWND owner");
    RECT bounds{};
    check_hresult(DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &bounds, sizeof(bounds)));
    auto capture = std::make_shared<Capture>();
    auto& r = capture->region;
    r = {std::stoi(argv[3]) - bounds.left, std::stoi(argv[4]) - bounds.top,
         std::stoi(argv[5]), std::stoi(argv[6]), std::stoi(argv[7]), std::stoi(argv[8]), std::stoi(argv[9])};
    auto factory = get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    GraphicsCaptureItem item{nullptr};
    check_hresult(factory->CreateForWindow(hwnd, guid_of<GraphicsCaptureItem>(), put_abi(item)));
    if (r.left < 0 || r.top < 0 || r.panelWidth <= 0 || r.panelWidth >= r.width || r.height <= 0 ||
        r.left + r.width > item.Size().Width || r.top + r.height > item.Size().Height)
        throw std::runtime_error("invalid terminal region");
    capture->box = {UINT(r.left), UINT(r.top), 0, UINT(r.left + r.width), UINT(r.top + r.height), 1};
    check_hresult(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, capture->device.put(), nullptr, capture->context.put()));
    D3D11_TEXTURE2D_DESC desc{UINT(r.width), UINT(r.height), 1, 1, DXGI_FORMAT_B8G8R8A8_UNORM,
        {1, 0}, D3D11_USAGE_STAGING, 0, D3D11_CPU_ACCESS_READ, 0};
    check_hresult(capture->device->CreateTexture2D(&desc, nullptr, capture->staging.put()));
    IDirect3DDevice device{nullptr};
    check_hresult(CreateDirect3D11DeviceFromDXGIDevice(capture->device.as<IDXGIDevice>().get(),
        reinterpret_cast<::IInspectable**>(put_abi(device))));
    auto pool = Direct3D11CaptureFramePool::CreateFreeThreaded(device, DirectXPixelFormat::B8G8R8A8UIntNormalized, 6, item.Size());
    auto token = pool.FrameArrived([capture](auto const& sender, auto const&) { capture->frame(sender); });
    auto session = pool.CreateCaptureSession(item);
    session.IsCursorCaptureEnabled(false);
    session.MinUpdateInterval(std::chrono::milliseconds(0));
    session.StartCapture();
    std::string stop;
    std::getline(std::cin, stop);
    session.Close();
    pool.FrameArrived(token);
    capture->frame(pool); // Classify queued frames before reporting success.
    {
        std::lock_guard lock(capture->gate);
        capture->closed = true;
        std::cout << "stopped " << capture->samples << std::endl;
    }

    pool.Close();
    return 0;
} catch (...) {
    std::cout << "error " << to_string(to_message()) << std::endl;
    return 1;
}
