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
    void init(ID3D11Texture2D* input, UINT width, UINT height, UINT fps) {
        const double ratio = std::min({1.0, 1920.0 / width, 1200.0 / height});
        w = (static_cast<UINT>(width * ratio) + 1) & ~1u;
        h = (static_cast<UINT>(height * ratio) + 1) & ~1u;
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
        rc.averageBitRate = std::clamp(w * h * fps / 6, 4000000u, 45000000u);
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
        if (ratio < 1.0) {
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

    void encode(ID3D11Texture2D* input, UINT width, UINT height) {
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
                if (!lock.bitstreamSizeInBytes || lock.bitstreamSizeInBytes > 3999995) throw HRESULT(E_INVALIDARG);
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

API HRESULT Encode(Encoder** state, IUnknown* surface, UINT w, UINT h, UINT fps, BYTE** data, int* length) try {
    ComPtr<IDirect3DDxgiInterfaceAccess> access;
    check(surface->QueryInterface(IID_PPV_ARGS(&access)));
    ComPtr<ID3D11Texture2D> input;
    check(access->GetInterface(IID_PPV_ARGS(&input)));
    D3D11_TEXTURE2D_DESC desc{};
    input->GetDesc(&desc);
    if (!w || !h || w > desc.Width || h > desc.Height || w > 8192 || h > 8192) return E_INVALIDARG;
    if (!*state) {
        *state = new Encoder();
        (*state)->init(input.Get(), w, h, fps);
    }
    (*state)->encode(input.Get(), w, h);
    *data = (*state)->bytes.data();
    *length = static_cast<int>((*state)->bytes.size());
    return S_OK;
} catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }

API void FreeEncoder(Encoder* state) { delete state; }
