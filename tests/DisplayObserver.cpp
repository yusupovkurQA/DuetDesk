#define NOMINMAX
#include <windows.h>
#include <roapi.h>
#include <d3d11.h>
#include <dwmapi.h>
#pragma comment(lib,"dwmapi.lib")
#include <dxgi1_2.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <algorithm>
#include <memory>
#include <cstring>
#include <vector>

using namespace winrt;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;
namespace {
struct Apartment {
    bool initialized=false;
    void open() {
        HRESULT hr=RoInitialize(RO_INIT_MULTITHREADED);
        if(hr!=RPC_E_CHANGED_MODE) { check_hresult(hr); initialized=true; }
    }
    ~Apartment() { if(initialized) RoUninitialize(); }
};
struct Observer {
    Apartment apartment;
    com_ptr<ID3D11Device> device;
    com_ptr<ID3D11DeviceContext> context;
    com_ptr<ID3D11Texture2D> staging;
    com_ptr<IDXGIOutputDuplication> duplication;
    Direct3D11CaptureFramePool pool{nullptr};
    GraphicsCaptureSession session{nullptr};
    int left, width, row[2];
    int fullWidth=0, fullHeight=0;
    std::vector<unsigned char> packed;
    LARGE_INTEGER frequency{};
    Observer(int x, int w, int center, int footer) : left(x), width(w), row{center,footer} {
        QueryPerformanceFrequency(&frequency);
    }
    void createDevice(IDXGIAdapter* adapter,D3D_DRIVER_TYPE type) {
        check_hresult(D3D11CreateDevice(adapter,type,nullptr,D3D11_CREATE_DEVICE_BGRA_SUPPORT,nullptr,0,D3D11_SDK_VERSION,
            device.put(),nullptr,context.put()));
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width=fullWidth ? fullWidth : width; desc.Height=fullHeight ? fullHeight : 2;
        desc.MipLevels=desc.ArraySize=1; desc.SampleDesc.Count=1;
        desc.Format=DXGI_FORMAT_B8G8R8A8_UNORM; desc.Usage=D3D11_USAGE_STAGING; desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
        check_hresult(device->CreateTexture2D(&desc,nullptr,staging.put()));
    }
    void openDuplication(HMONITOR monitor) {
        com_ptr<IDXGIFactory1> factory;
        check_hresult(CreateDXGIFactory1(IID_PPV_ARGS(factory.put())));
        for(UINT i=0;;i++) {
            com_ptr<IDXGIAdapter1> adapter;
            check_hresult(factory->EnumAdapters1(i,adapter.put()));
            for(UINT j=0;;j++) {
                com_ptr<IDXGIOutput> out;
                if(FAILED(adapter->EnumOutputs(j,out.put()))) break;
                DXGI_OUTPUT_DESC od{};
                check_hresult(out->GetDesc(&od));
                if(od.Monitor!=monitor) continue;
                createDevice(adapter.get(),D3D_DRIVER_TYPE_UNKNOWN);
                check_hresult(out.as<IDXGIOutput1>()->DuplicateOutput(device.get(),duplication.put()));
                return;
            }
        }
    }
    void openWgc(HMONITOR monitor) {
        apartment.open();
        if(!GraphicsCaptureSession::IsSupported()) throw_hresult(E_NOTIMPL);
        try { createDevice(nullptr,D3D_DRIVER_TYPE_HARDWARE); }
        catch(hresult_error const&) { device=nullptr; context=nullptr; staging=nullptr; createDevice(nullptr,D3D_DRIVER_TYPE_WARP); }
        com_ptr<::IInspectable> inspectable;
        check_hresult(CreateDirect3D11DeviceFromDXGIDevice(device.as<IDXGIDevice>().get(),inspectable.put()));
        GraphicsCaptureItem item{nullptr};
        auto activation=get_activation_factory<GraphicsCaptureItem,IGraphicsCaptureItemInterop>();
        check_hresult(activation->CreateForMonitor(monitor,guid_of<GraphicsCaptureItem>(),put_abi(item)));
        pool=Direct3D11CaptureFramePool::CreateFreeThreaded(inspectable.as<IDirect3DDevice>(),
            DirectXPixelFormat::B8G8R8A8UIntNormalized,3,item.Size());
        session=pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled(false);
        if(auto v5=session.try_as<IGraphicsCaptureSession5>()) v5.MinUpdateInterval(std::chrono::milliseconds(0));
        session.StartCapture();
    }
    void readRows(ID3D11Texture2D* image,unsigned char* dest) {
        if(fullWidth) {
            D3D11_TEXTURE2D_DESC desc{};
            image->GetDesc(&desc);
            if(desc.Width!=static_cast<UINT>(fullWidth) || desc.Height!=static_cast<UINT>(fullHeight)) throw_hresult(E_INVALIDARG);
            context->CopyResource(staging.get(),image);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            check_hresult(context->Map(staging.get(),0,D3D11_MAP_READ,0,&mapped));
            for(int y=0;y<fullHeight;y++) {
                auto input=static_cast<const unsigned char*>(mapped.pData)+static_cast<size_t>(y)*mapped.RowPitch;
                auto bgr=packed.data()+static_cast<size_t>(y)*fullWidth*3;
                for(int x=0;x<fullWidth;x++) {
                    bgr[3*x]=input[4*x]; bgr[3*x+1]=input[4*x+1]; bgr[3*x+2]=input[4*x+2];
                }
            }
            context->Unmap(staging.get(),0);
            for(int i=0;i<2;i++) {
                auto input=packed.data()+(static_cast<size_t>(row[i])*fullWidth+left)*3;
                for(int x=0;x<width;x++) {
                    auto output=dest+(i*width+x)*4;
                    std::memcpy(output,input+x*3,3);
                    output[3]=0xff;
                }
            }
            return;
        }
        for(int i=0;i<2;i++) {
            UINT x=left,y=row[i];
            D3D11_BOX box{x,y,0,x+static_cast<UINT>(width),y+1,1};
            context->CopySubresourceRegion(staging.get(),0,0,i,0,image,0,&box);
        }
        D3D11_MAPPED_SUBRESOURCE mapped{};
        check_hresult(context->Map(staging.get(),0,D3D11_MAP_READ,0,&mapped));
        for(int i=0;i<2;i++) std::memcpy(dest+i*width*4,static_cast<BYTE*>(mapped.pData)+i*mapped.RowPitch,width*4);
        context->Unmap(staging.get(),0);
    }
    int read(unsigned char* dest,LONGLONG* ticks,int* missed) {
        if(duplication) {
            DXGI_OUTDUPL_FRAME_INFO frame{}; com_ptr<IDXGIResource> resource;
            HRESULT hr=duplication->AcquireNextFrame(0,&frame,resource.put());
            if(hr==DXGI_ERROR_WAIT_TIMEOUT) return 0;
            check_hresult(hr);
            struct Release { IDXGIOutputDuplication* out; ~Release() { out->ReleaseFrame(); } } release{duplication.get()};
            if(!frame.LastPresentTime.QuadPart) return 0;
            *ticks=frame.LastPresentTime.QuadPart;
            *missed=std::max(static_cast<int>(frame.AccumulatedFrames)-1,0);
            readRows(resource.as<ID3D11Texture2D>().get(),dest);
        } else {
            auto frame=pool.TryGetNextFrame();
            if(!frame) return 0;
            *ticks=static_cast<LONGLONG>(static_cast<double>(frame.SystemRelativeTime().count())*frequency.QuadPart/10000000.);
            *missed=0;
            com_ptr<ID3D11Texture2D> texture;
            check_hresult(frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>()
                ->GetInterface(IID_PPV_ARGS(texture.put())));
            readRows(texture.get(),dest);
        }
        return 1;
    }
    ~Observer() { if(session)session.Close(); if(pool)pool.Close(); }
};
}
extern "C" __declspec(dllexport) HRESULT WINAPI OpenObserver(int method,int monitorX,int monitorY,int left,int width,
        int center,int footer,void** handle) noexcept {
    try {
        HMONITOR mon=MonitorFromPoint({monitorX,monitorY},MONITOR_DEFAULTTONULL);
        if(!mon || !handle) return E_INVALIDARG;
        auto obj=std::make_unique<Observer>(left,width,center,footer);
        if(method==3 || method==4) {
            MONITORINFO info{sizeof(MONITORINFO)};
            if(!GetMonitorInfo(mon,&info)) return HRESULT_FROM_WIN32(GetLastError());
            obj->fullWidth=info.rcMonitor.right-info.rcMonitor.left;
            obj->fullHeight=info.rcMonitor.bottom-info.rcMonitor.top;
            obj->packed.resize(static_cast<size_t>(obj->fullWidth)*obj->fullHeight*3);
        }
        if(method==1 || method==4) obj->openDuplication(mon); else obj->openWgc(mon);
        *handle=obj.release();
        return S_OK;
    } catch(...) {return to_hresult();}
}
extern "C" __declspec(dllexport) HRESULT WINAPI DisplayRefresh(int x,int y,int* hz,unsigned int* numerator,unsigned int* denominator,
        LONGLONG* period) noexcept {
    MONITORINFOEXW info{};
    info.cbSize=sizeof(info);
    auto mon=MonitorFromPoint({x,y},MONITOR_DEFAULTTONULL);
    if(!GetMonitorInfoW(mon,&info)) return HRESULT_FROM_WIN32(GetLastError());
    DEVMODEW mode{};
    mode.dmSize=sizeof(mode);
    if(!EnumDisplaySettingsW(info.szDevice,ENUM_CURRENT_SETTINGS,&mode)) return E_FAIL;
    *hz=mode.dmDisplayFrequency;
    DWM_TIMING_INFO timing{sizeof(DWM_TIMING_INFO)};
    HRESULT hr=DwmGetCompositionTimingInfo(nullptr,&timing);
    if(SUCCEEDED(hr)) {
        *numerator=timing.rateRefresh.uiNumerator; *denominator=timing.rateRefresh.uiDenominator;
        *period=timing.qpcRefreshPeriod;
    }
    return hr;
}
extern "C" __declspec(dllexport) int WINAPI ReadObserver(Observer* obj,unsigned char* dest,LONGLONG* ticks,int* missed) noexcept {
    try {return obj->read(dest,ticks,missed);} catch(...) {return to_hresult();}
}
extern "C" __declspec(dllexport) HRESULT WINAPI WgcOptions(Observer* obj,LONGLONG* interval,int* cursor) noexcept {
    try {
        *cursor=obj->session.IsCursorCaptureEnabled() ? 1 : 0;
        auto v5=obj->session.try_as<IGraphicsCaptureSession5>();
        *interval=v5 ? v5.MinUpdateInterval().count() : -1;
        return S_OK;
    } catch(...) {return to_hresult();}
}
extern "C" __declspec(dllexport) HRESULT WINAPI CheckScrollImage(Observer* obj,const unsigned char* content,int bytes,
        int firstRow,int rowHeight,RECT marker,int* different,int* strong,int* wrongCells,LONGLONG* rgbTotal) noexcept {
    if(!obj || !obj->fullWidth || !content || firstRow<0 || rowHeight<=0) return E_INVALIDARG;
    const int w=obj->fullWidth,h=obj->fullHeight;
    if(static_cast<LONGLONG>(firstRow+h)*w*3>bytes) return E_INVALIDARG;
    *different=*strong=*wrongCells=0; *rgbTotal=0;
    for(int y=0;y<h;y++) {
        auto expected=content+static_cast<size_t>(firstRow+y)*w*3;
        auto current=obj->packed.data()+static_cast<size_t>(y)*w*3;
        if(std::memcmp(expected,current,w*3)==0) continue;
        for(int x=0;x<w;x++,expected+=3,current+=3) {
            if(y>=marker.top && y<marker.bottom && x>=marker.left && x<marker.right) continue;
            int b=std::abs(static_cast<int>(expected[0])-current[0]);
            int g=std::abs(static_cast<int>(expected[1])-current[1]);
            int r=std::abs(static_cast<int>(expected[2])-current[2]);
            if(!(r|g|b)) continue;
            (*different)++;
            *rgbTotal+=r+g+b;
            auto worst=std::max({b,g,r});
            if(worst>=48) {
                (*strong)++;
                if(y%rowHeight==rowHeight/2 && (x==40 || x==w-40)) (*wrongCells)++;
            }
        }
    }
    return S_OK;
}
extern "C" __declspec(dllexport) const unsigned char* WINAPI LastFullImage(Observer* obj) noexcept {
    return obj && obj->fullWidth ? obj->packed.data() : nullptr;
}
extern "C" __declspec(dllexport) void WINAPI CloseObserver(Observer* obj) noexcept { delete obj; }
