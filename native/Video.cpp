#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_2.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <wmcodecdsp.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <algorithm>
#include <vector>
#include <cstring>
#include <nvEncodeAPI.h>

using Microsoft::WRL::ComPtr;
using Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
#define API extern "C" __declspec(dllexport)
static void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
static void nv(NVENCSTATUS status) { if (status != NV_ENC_SUCCESS) throw HRESULT(0x80040000 | status); }

struct Encoder {
    HMODULE module = nullptr;
    NV_ENCODE_API_FUNCTION_LIST api{};
    void *session = nullptr, *registered = nullptr, *output = nullptr;
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> scalingContext;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> scaler;
    ComPtr<ID3D11VideoProcessorOutputView> scaled;
    UINT w = 0, h = 0, index = 0;
    std::vector<BYTE> bytes;

    ~Encoder() {
        if (output) api.nvEncDestroyBitstreamBuffer(session, output);
        if (registered) api.nvEncUnregisterResource(session, registered);
        if (session) api.nvEncDestroyEncoder(session);
        if (module) FreeLibrary(module);
    }
    void init(ID3D11Texture2D* input, UINT width, UINT height, UINT targetWidth, UINT targetHeight, UINT fps) {
        w = (targetWidth + 1) & ~1u;
        h = (targetHeight + 1) & ~1u;
        if (w < 160 || h < 96) throw HRESULT(E_INVALIDARG);
        module = LoadLibraryExW(L"nvEncodeAPI64.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!module) throw HRESULT(E_NOINTERFACE);
        auto create = reinterpret_cast<decltype(&NvEncodeAPICreateInstance)>(GetProcAddress(module, "NvEncodeAPICreateInstance"));
        if (!create) throw HRESULT(E_NOINTERFACE);
        api.version = NV_ENCODE_API_FUNCTION_LIST_VER;
        nv(create(&api));
        ComPtr<ID3D11Device> device;
        input->GetDevice(&device);
        device->GetImmediateContext(&context);
        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS open{};
        open.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
        open.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
        open.device = device.Get();
        open.apiVersion = NVENCAPI_VERSION;
        nv(api.nvEncOpenEncodeSessionEx(&open, &session));
        NV_ENC_PRESET_CONFIG preset{};
        preset.version = NV_ENC_PRESET_CONFIG_VER;
        preset.presetCfg.version = NV_ENC_CONFIG_VER;
        const auto codec = NV_ENC_CODEC_H264_GUID;
        const auto speed = NV_ENC_PRESET_P2_GUID;
        const auto latency = NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
        nv(api.nvEncGetEncodePresetConfigEx(session, codec, speed, latency, &preset));
        auto &config = preset.presetCfg;
        config.gopLength = fps * 2;
        config.frameIntervalP = 1;
        config.profileGUID = NV_ENC_H264_PROFILE_HIGH_GUID;
        auto &h264 = config.encodeCodecConfig.h264Config;
        h264.repeatSPSPPS = 1;
        h264.idrPeriod = config.gopLength;
        h264.maxNumRefFrames = 1;
        auto &rc = config.rcParams;
        rc.enableLookahead = 0;
        rc.zeroReorderDelay = 1;
        rc.rateControlMode = NV_ENC_PARAMS_RC_VBR;
        // Keep the same per-pixel target for fast ultrawide motion.
        rc.averageBitRate = std::clamp(w * h * fps / 6, 4000000u, 100000000u);
        rc.maxBitRate = rc.averageBitRate * 2;
        rc.targetQuality = 19;
        NV_ENC_INITIALIZE_PARAMS params{};
        params.version = NV_ENC_INITIALIZE_PARAMS_VER;
        params.encodeGUID = codec;
        params.presetGUID = speed;
        params.tuningInfo = latency;
        params.encodeWidth = params.darWidth = w;
        params.encodeHeight = params.darHeight = h;
        params.frameRateNum = fps;
        params.frameRateDen = 1;
        params.enablePTD = 1;
        params.encodeConfig = &config;
        nv(api.nvEncInitializeEncoder(session, &params));

        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_RENDER_TARGET;
        check(device->CreateTexture2D(&desc, nullptr, &texture));
        if (targetWidth < width || targetHeight < height) {
            check(device.As(&video));
            check(context.As(&scalingContext));
            D3D11_VIDEO_PROCESSOR_CONTENT_DESC content{};
            content.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
            content.InputFrameRate = content.OutputFrameRate = {fps, 1};
            content.InputWidth = width;
            content.InputHeight = height;
            content.OutputWidth = w;
            content.OutputHeight = h;
            check(video->CreateVideoProcessorEnumerator(&content, &formats));
            check(video->CreateVideoProcessor(formats.Get(), 0, &scaler));
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
            view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            check(video->CreateVideoProcessorOutputView(texture.Get(), formats.Get(), &view, &scaled));
            scalingContext->VideoProcessorSetStreamAutoProcessingMode(scaler.Get(), 0, FALSE);
        }
        NV_ENC_REGISTER_RESOURCE reg{};
        reg.version = NV_ENC_REGISTER_RESOURCE_VER;
        reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
        reg.resourceToRegister = texture.Get();
        reg.width = w;
        reg.height = h;
        reg.bufferFormat = NV_ENC_BUFFER_FORMAT_ARGB;
        nv(api.nvEncRegisterResource(session, &reg));
        registered = reg.registeredResource;
        NV_ENC_CREATE_BITSTREAM_BUFFER buf{};
        buf.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
        nv(api.nvEncCreateBitstreamBuffer(session, &buf));
        output = buf.bitstreamBuffer;
    }

    void encode(ID3D11Texture2D* input, UINT width, UINT height, UINT packetLimit) {
        if (scaler) {
            D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc{};
            desc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
            ComPtr<ID3D11VideoProcessorInputView> view;
            check(video->CreateVideoProcessorInputView(input, formats.Get(), &desc, &view));
            D3D11_VIDEO_PROCESSOR_STREAM stream{};
            stream.Enable = TRUE;
            stream.pInputSurface = view.Get();
            check(scalingContext->VideoProcessorBlt(scaler.Get(), scaled.Get(), 0, 1, &stream));
        } else {
            D3D11_BOX box{0, 0, 0, width, height, 1};
            context->CopySubresourceRegion(texture.Get(), 0, 0, 0, 0, input, 0, &box);
        }
        NV_ENC_MAP_INPUT_RESOURCE map{};
        map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
        map.registeredResource = registered;
        nv(api.nvEncMapInputResource(session, &map));
        NV_ENC_PIC_PARAMS pic{};
        pic.version = NV_ENC_PIC_PARAMS_VER;
        pic.inputBuffer = map.mappedResource;
        pic.bufferFmt = map.mappedBufferFmt;
        pic.inputWidth = w;
        pic.inputHeight = h;
        pic.frameIdx = index++;
        pic.outputBitstream = output;
        pic.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
        try {
            nv(api.nvEncEncodePicture(session, &pic));
            NV_ENC_LOCK_BITSTREAM lock{};
            lock.version = NV_ENC_LOCK_BITSTREAM_VER;
            lock.outputBitstream = output;
            nv(api.nvEncLockBitstream(session, &lock));
            try {
                if (!lock.bitstreamSizeInBytes || lock.bitstreamSizeInBytes > packetLimit - 5) throw HRESULT(E_INVALIDARG);
                bytes.resize(5 + lock.bitstreamSizeInBytes);
                bytes[0] = 1;
                memcpy(bytes.data() + 1, &w, 2);
                memcpy(bytes.data() + 3, &h, 2);
                memcpy(bytes.data() + 5, lock.bitstreamBufferPtr, lock.bitstreamSizeInBytes);
            } catch (...) {
                api.nvEncUnlockBitstream(session, output);
                throw;
            }
            nv(api.nvEncUnlockBitstream(session, output));
        } catch (...) {
            api.nvEncUnmapInputResource(session, map.mappedResource);
            throw;
        }
        nv(api.nvEncUnmapInputResource(session, map.mappedResource));
    }
};

API HRESULT EncodeSized(Encoder** state, IUnknown* surface, UINT w, UINT h, UINT targetWidth, UINT targetHeight,
                        UINT fps, UINT packetLimit, BYTE** data, int* length) try {
    ComPtr<IDirect3DDxgiInterfaceAccess> access;
    check(surface->QueryInterface(IID_PPV_ARGS(&access)));
    ComPtr<ID3D11Texture2D> input;
    check(access->GetInterface(IID_PPV_ARGS(&input)));
    D3D11_TEXTURE2D_DESC desc{};
    input->GetDesc(&desc);
    if (!w || !h || w > desc.Width || h > desc.Height || w > 8192 || h > 8192) return E_INVALIDARG;
    if (targetWidth > w || targetHeight > h || packetLimit <= 5 || !fps || fps > 240) return E_INVALIDARG;
    if (!*state) {
        *state = new Encoder();
        (*state)->init(input.Get(), w, h, targetWidth, targetHeight, fps);
    }
    (*state)->encode(input.Get(), w, h, packetLimit);
    *data = (*state)->bytes.data();
    *length = static_cast<int>((*state)->bytes.size());
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

API void FreeEncoder(Encoder* state) { delete state; }

struct Decoder {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<IMFTransform> transform;
    ComPtr<IDXGISwapChain1> swap;
    ComPtr<ID3D11VideoDevice> video;
    ComPtr<ID3D11VideoContext> processorContext;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorOutputView> target;
    UINT w = 0, h = 0, outW = 0, outH = 0;
    LONGLONG pts = 0;
    bool started = false;

    ~Decoder() {
        if (transform) {
            transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, 0);
            transform.Reset();
        }
        if (started) MFShutdown();
    }

    void init(HWND hwnd, UINT width, UINT height) {
        w = width;
        h = height;
        check(MFStartup(MF_VERSION, MFSTARTUP_LITE));
        started = true;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
              D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT,
              nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context));
        ComPtr<ID3D10Multithread> threads;
        check(context.As(&threads));
        threads->SetMultithreadProtected(TRUE);
        check(device.As(&video));
        check(context.As(&processorContext));
        UINT reset;
        check(MFCreateDXGIDeviceManager(&reset, &manager));
        check(manager->ResetDevice(device.Get(), reset));
        check(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
        ComPtr<IMFAttributes> attributes;
        check(transform->GetAttributes(&attributes));
        check(attributes->SetUINT32(MF_LOW_LATENCY, TRUE));
        check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(manager.Get())));
        ComPtr<IMFMediaType> input;
        check(MFCreateMediaType(&input));
        check(input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        check(input->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
        check(MFSetAttributeSize(input.Get(), MF_MT_FRAME_SIZE, w, h));
        check(input->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        check(transform->SetInputType(0, input.Get(), 0));
        setOutput();
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));

        ComPtr<IDXGIDevice1> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        check(device.As(&dxgi));
        check(dxgi->SetMaximumFrameLatency(1));
        check(dxgi->GetAdapter(&adapter));
        check(adapter->GetParent(IID_PPV_ARGS(&factory)));
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL;
        check(factory->CreateSwapChainForHwnd(device.Get(), hwnd, &desc, nullptr, nullptr, &swap));
        check(factory->MakeWindowAssociation(hwnd, DXGI_MWA_NO_ALT_ENTER));
    }

    void setOutput() {
        for (DWORD i = 0; i < 32; ++i) {
            ComPtr<IMFMediaType> type;
            check(transform->GetOutputAvailableType(0, i, &type));
            GUID subtype;
            check(type->GetGUID(MF_MT_SUBTYPE, &subtype));
            if (subtype != MFVideoFormat_NV12) continue;
            UINT x, y;
            check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &x, &y));
            if (x < w || y < h || x > w + 31 || y > h + 31) throw HRESULT(E_INVALIDARG);
            check(transform->SetOutputType(0, type.Get(), 0));
            return;
        }
        throw HRESULT(MF_E_INVALIDMEDIATYPE);
    }

    void resize(UINT width, UINT height) {
        target.Reset();
        processor.Reset();
        formats.Reset();
        check(swap->ResizeBuffers(0, width, height, DXGI_FORMAT_UNKNOWN, 0));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputFrameRate = desc.OutputFrameRate = {60, 1};
        desc.InputWidth = w;
        desc.InputHeight = h;
        desc.OutputWidth = outW = width;
        desc.OutputHeight = outH = height;
        desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        check(video->CreateVideoProcessorEnumerator(&desc, &formats));
        check(video->CreateVideoProcessor(formats.Get(), 0, &processor));
        ComPtr<ID3D11Texture2D> back;
        check(swap->GetBuffer(0, IID_PPV_ARGS(&back)));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        check(video->CreateVideoProcessorOutputView(back.Get(), formats.Get(), &view, &target));
        processorContext->VideoProcessorSetStreamAutoProcessingMode(processor.Get(), 0, FALSE);
        processorContext->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    }

    void present(IMFSample* sample, UINT width, UINT height, RECT dest) {
        ComPtr<IMFMediaBuffer> buffer;
        ComPtr<IMFDXGIBuffer> gpu;
        ComPtr<ID3D11Texture2D> texture;
        check(sample->GetBufferByIndex(0, &buffer));
        check(buffer.As(&gpu));
        check(gpu->GetResource(IID_PPV_ARGS(&texture)));
        UINT slice;
        check(gpu->GetSubresourceIndex(&slice));
        render(texture.Get(), slice, w, h, width, height, dest);
    }

    void render(ID3D11Texture2D* texture, UINT slice, UINT srcW, UINT srcH, UINT width, UINT height, RECT dest) {
        if (width != outW || height != outH) resize(width, height);
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC input{};
        input.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        input.Texture2D.ArraySlice = slice;
        ComPtr<ID3D11VideoProcessorInputView> view;
        check(video->CreateVideoProcessorInputView(texture, formats.Get(), &input, &view));
        RECT src{0, 0, LONG(srcW), LONG(srcH)};
        processorContext->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &src);
        processorContext->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &dest);
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = view.Get();
        check(processorContext->VideoProcessorBlt(processor.Get(), target.Get(), 0, 1, &stream));
        check(swap->Present(0, 0));
    }

    // Keep the H.264 reference frames intact. The next predicted frame must
    // still decode normally, even if the viewer has shown a still for minutes.
    void still(const BYTE* pixels, UINT srcW, UINT srcH, UINT width, UINT height, RECT dest) {
        ComPtr<ID3D11Texture2D> texture;
        if (width == srcW && height == srcH) {
            if (width != outW || height != outH) resize(width, height);
            check(swap->GetBuffer(0, IID_PPV_ARGS(&texture)));
            context->UpdateSubresource(texture.Get(), 0, nullptr, pixels, srcW * 4, 0);
            check(swap->Present(0, 0));
            return;
        }
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = srcW;
        desc.Height = srcH;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        D3D11_SUBRESOURCE_DATA data{pixels, srcW * 4, 0};
        check(device->CreateTexture2D(&desc, &data, &texture));
        render(texture.Get(), 0, srcW, srcH, width, height, dest);
    }

    HRESULT decode(BYTE* bytes, DWORD length, UINT width, UINT height, RECT dest) {
        ComPtr<IMFSample> input;
        ComPtr<IMFMediaBuffer> buffer;
        check(MFCreateSample(&input));
        check(MFCreateMemoryBuffer(length, &buffer));
        BYTE* write;
        check(buffer->Lock(&write, nullptr, nullptr));
        memcpy(write, bytes, length);
        check(buffer->Unlock());
        check(buffer->SetCurrentLength(length));
        check(input->AddBuffer(buffer.Get()));
        check(input->SetSampleTime(pts));
        check(input->SetSampleDuration(83333));
        pts += 83333;
        check(transform->ProcessInput(0, input.Get(), 0));
        bool displayed = false;
        for (int i = 0; i < 8; ++i) {
            MFT_OUTPUT_DATA_BUFFER output{};
            DWORD flags = 0;
            HRESULT hr = transform->ProcessOutput(0, 1, &output, &flags);
            if (output.pEvents) output.pEvents->Release();
            ComPtr<IMFSample> sample;
            sample.Attach(output.pSample);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return displayed ? S_OK : S_FALSE;
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE) { setOutput(); continue; }
            check(hr);
            if (!sample) return E_UNEXPECTED;
            present(sample.Get(), width, height, dest);
            displayed = true;
        }
        return E_UNEXPECTED;
    }
};

API HRESULT Decode(Decoder** state, HWND hwnd, BYTE* data, int length, UINT w, UINT h, UINT width, UINT height, RECT dest) try {
    if (!*state) {
        *state = new Decoder();
        (*state)->init(hwnd, w, h);
    }
    if (w != (*state)->w || h != (*state)->h || length < 6) return E_INVALIDARG;
    return (*state)->decode(data + 5, length - 5, width, height, dest);
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

API void FreeDecoder(Decoder* state) { delete state; }

API HRESULT PresentStill(Decoder* state, const BYTE* pixels, UINT length, UINT w, UINT h,
                         UINT width, UINT height, RECT dest) try {
    if (!state || !pixels || !w || !h || !width || !height ||
        ((w + 1) & ~1u) != state->w || ((h + 1) & ~1u) != state->h ||
        UINT64(w) * h * 4 != length) return E_INVALIDARG;
    state->still(pixels, w, h, width, height, dest);
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
