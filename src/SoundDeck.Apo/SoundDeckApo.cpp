#include "apo_interfaces.h"
#include <sddl.h>
#include <cstring>
#include <cwchar>
#include <cmath>
#include <new>

static HMODULE g_hModule = nullptr;
static volatile LONG g_dllRefCount = 0;
static thread_local int g_childInitDepth = 0;

static void CopyWideSafe(wchar_t* dst, size_t dstCap, const wchar_t* src) {
    if (!dst || dstCap == 0) return;
    dst[0] = L'\0';
    if (!src) return;
    size_t i = 0;
    while (i + 1 < dstCap && src[i] != L'\0') {
        dst[i] = src[i];
        ++i;
    }
    dst[i] = L'\0';
}

static void AppendWideSafe(wchar_t* dst, size_t dstCap, const wchar_t* suffix) {
    if (!dst || dstCap == 0 || !suffix) return;
    size_t len = 0;
    while (len < dstCap && dst[len] != L'\0') ++len;
    size_t i = 0;
    while (len + 1 < dstCap && suffix[i] != L'\0') {
        dst[len++] = suffix[i++];
    }
    if (len < dstCap) dst[len] = L'\0';
}

static bool ExtractBraceGuidW(const wchar_t* input, wchar_t* outBuf, size_t outCap) {
    if (!input || !outBuf || outCap < 39) return false;
    const wchar_t* lastOpen = nullptr;
    const wchar_t* lastClose = nullptr;
    for (const wchar_t* p = input; *p != L'\0'; ++p) {
        if (*p == L'{') lastOpen = p;
        else if (*p == L'}') lastClose = p;
    }
    if (!lastOpen || !lastClose || lastClose <= lastOpen) return false;
    size_t len = static_cast<size_t>(lastClose - lastOpen + 1);
    if (len != 38 || len >= outCap) return false;
    for (size_t i = 0; i < len; ++i) outBuf[i] = lastOpen[i];
    outBuf[len] = L'\0';
    return true;
}

static bool ReadRegStringW(HKEY root, const wchar_t* subKey, const wchar_t* valueName, wchar_t* outBuf, size_t outChars) {
    if (!outBuf || outChars == 0) return false;
    outBuf[0] = L'\0';
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(root, subKey, 0, KEY_READ | KEY_WOW64_64KEY, &hKey) != ERROR_SUCCESS) {
        return false;
    }
    DWORD type = 0;
    DWORD cbData = static_cast<DWORD>((outChars - 1) * sizeof(wchar_t));
    LONG res = RegQueryValueExW(hKey, valueName, nullptr, &type, reinterpret_cast<LPBYTE>(outBuf), &cbData);
    RegCloseKey(hKey);
    if (res != ERROR_SUCCESS || (type != REG_SZ && type != REG_EXPAND_SZ) || cbData < sizeof(wchar_t)) {
        outBuf[0] = L'\0';
        return false;
    }
    size_t chars = cbData / sizeof(wchar_t);
    if (chars >= outChars) chars = outChars - 1;
    outBuf[chars] = L'\0';
    return outBuf[0] != L'\0';
}

static inline float SanitizeSample(float x) {
    return std::isfinite(x) ? x : 0.0f;
}

static inline DWORD DefaultChannelMask(DWORD channels) {
    switch (channels) {
        case 1: return 0x00000004U; // SPEAKER_FRONT_CENTER
        case 2: return 0x00000003U; // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
        case 4: return 0x00000033U;
        case 6: return 0x0000003FU;
        case 8: return 0x0000063FU;
        default: return 0U;
    }
}

static inline float SoftLimitSample(float x) {
    x = SanitizeSample(x);
    if (x > 0.92f) {
        float excess = x - 0.92f;
        return 0.92f + 0.07f * (excess / (1.0f + excess));
    }
    if (x < -0.92f) {
        float excess = -x - 0.92f;
        return -(0.92f + 0.07f * (excess / (1.0f + excess)));
    }
    return x;
}

static inline float ClampGain(float g) {
    if (!(g >= 0.0f)) return 0.0f;
    if (g > 4.0f) return 4.0f;
    return g;
}

static inline bool IsFloat32Format(const UNCOMPRESSEDAUDIOFORMAT& fmt) {
    return IsEqualGUID(fmt.guidFormatType, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT_Local) &&
           fmt.dwBytesPerSampleContainer == 4 &&
           fmt.dwValidBitsPerSample == 32 &&
           fmt.dwSamplesPerFrame >= 1 &&
           fmt.dwSamplesPerFrame <= 32 &&
           fmt.fFramesPerSecond >= 8000.0f &&
           fmt.fFramesPerSecond <= 384000.0f;
}

// ---------------------------------------------------------------------------
// Non-delegating IUnknown for COM Aggregation (required by Windows audiodg.exe)
// ---------------------------------------------------------------------------

struct INonDelegatingUnknown {
    virtual HRESULT STDMETHODCALLTYPE NonDelegatingQueryInterface(REFIID riid, void** ppv) = 0;
    virtual ULONG   STDMETHODCALLTYPE NonDelegatingAddRef() = 0;
    virtual ULONG   STDMETHODCALLTYPE NonDelegatingRelease() = 0;
};

// ---------------------------------------------------------------------------
// Lightweight COM IAudioMediaType implementation for format negotiation
// ---------------------------------------------------------------------------

class CSimpleAudioMediaType final : public IAudioMediaType {
public:
    explicit CSimpleAudioMediaType(const UNCOMPRESSEDAUDIOFORMAT& ufmt)
        : _refCount(1), _ufmt(ufmt) {
        InterlockedIncrement(&g_dllRefCount);
        std::memset(&_wfe, 0, sizeof(_wfe));
        _wfe.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        _wfe.Format.nChannels = static_cast<WORD>(ufmt.dwSamplesPerFrame);
        _wfe.Format.nSamplesPerSec = static_cast<DWORD>(ufmt.fFramesPerSecond + 0.5f);
        _wfe.Format.wBitsPerSample = static_cast<WORD>(ufmt.dwBytesPerSampleContainer * 8);
        _wfe.Format.nBlockAlign = static_cast<WORD>(_wfe.Format.nChannels * ufmt.dwBytesPerSampleContainer);
        _wfe.Format.nAvgBytesPerSec = _wfe.Format.nSamplesPerSec * _wfe.Format.nBlockAlign;
        _wfe.Format.cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX);
        _wfe.Samples.wValidBitsPerSample = static_cast<WORD>(ufmt.dwValidBitsPerSample);
        _wfe.dwChannelMask = ufmt.dwChannelMask;
        _wfe.SubFormat = ufmt.guidFormatType;
    }

    ~CSimpleAudioMediaType() {
        InterlockedDecrement(&g_dllRefCount);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IAudioMediaType_Local)) {
            *ppv = static_cast<IAudioMediaType*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&_refCount));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        LONG c = InterlockedDecrement(&_refCount);
        if (c == 0) {
            delete this;
        }
        return static_cast<ULONG>(c);
    }

    HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) override {
        if (!pfCompressed) return E_POINTER;
        *pfCompressed = FALSE;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaType* pIAudioType, DWORD* pdwFlags) override {
        if (!pIAudioType || !pdwFlags) return E_POINTER;
        *pdwFlags = 0;
        BOOL otherCompressed = FALSE;
        if (FAILED(pIAudioType->IsCompressedFormat(&otherCompressed)) || otherCompressed) {
            return S_FALSE;
        }
        UNCOMPRESSEDAUDIOFORMAT other{};
        if (FAILED(pIAudioType->GetUncompressedAudioFormat(&other))) {
            return S_FALSE;
        }
        DWORD flags = 0;
        if (IsEqualGUID(_ufmt.guidFormatType, other.guidFormatType)) {
            flags |= AUDIOMEDIATYPE_EQUAL_FORMAT_TYPES;
        }
        if (_ufmt.dwSamplesPerFrame == other.dwSamplesPerFrame &&
            _ufmt.dwBytesPerSampleContainer == other.dwBytesPerSampleContainer &&
            _ufmt.dwValidBitsPerSample == other.dwValidBitsPerSample &&
            std::fabs(_ufmt.fFramesPerSecond - other.fFramesPerSecond) < 0.5f &&
            _ufmt.dwChannelMask == other.dwChannelMask) {
            flags |= AUDIOMEDIATYPE_EQUAL_FORMAT_DATA;
        }
        *pdwFlags = flags;
        return (flags == (AUDIOMEDIATYPE_EQUAL_FORMAT_TYPES | AUDIOMEDIATYPE_EQUAL_FORMAT_DATA)) ? S_OK : S_FALSE;
    }

    const WAVEFORMATEX* STDMETHODCALLTYPE GetAudioFormat(void) override {
        return &_wfe.Format;
    }

    HRESULT STDMETHODCALLTYPE GetUncompressedAudioFormat(UNCOMPRESSEDAUDIOFORMAT* pUncompressedAudioFormat) override {
        if (!pUncompressedAudioFormat) return E_POINTER;
        *pUncompressedAudioFormat = _ufmt;
        return S_OK;
    }

private:
    volatile LONG _refCount;
    UNCOMPRESSEDAUDIOFORMAT _ufmt;
    WAVEFORMATEXTENSIBLE _wfe;
};

// ---------------------------------------------------------------------------
// Shared Memory Mapping Manager (one process-wide mapping inside audiodg.exe)
// ---------------------------------------------------------------------------

static volatile LONG g_processDetaching = 0;

static constexpr uint32_t SOUNDDECK_APO_MAGIC_INIT = 0x53444149U; // 'SDAI'

static void DecrementActiveInstancesSafe(volatile LONG* ptr) {
    if (!ptr) return;
    for (;;) {
        LONG cur = InterlockedCompareExchange(ptr, 0, 0);
        if (cur <= 0) return;
        if (InterlockedCompareExchange(ptr, cur - 1, cur) == cur) return;
    }
}

class SharedMemoryChannel {
public:
    SharedMemoryChannel() : _hMap(nullptr), _state(nullptr), _initialized(false) {
        InitializeCriticalSection(&_cs);
    }

    ~SharedMemoryChannel() {
        if (InterlockedCompareExchange(&g_processDetaching, 0, 0) != 0) {
            return;
        }
        Close();
        DeleteCriticalSection(&_cs);
    }

    SoundDeckApoSharedState* GetOrOpen() {
        auto* cached = static_cast<SoundDeckApoSharedState*>(
            InterlockedCompareExchangePointer(reinterpret_cast<PVOID volatile*>(&_state), nullptr, nullptr));
        if (cached != nullptr) {
            return cached;
        }
        EnterCriticalSection(&_cs);
        cached = static_cast<SoundDeckApoSharedState*>(
            InterlockedCompareExchangePointer(reinterpret_cast<PVOID volatile*>(&_state), nullptr, nullptr));
        if (cached == nullptr) {
            OpenLocked();
            cached = static_cast<SoundDeckApoSharedState*>(
                InterlockedCompareExchangePointer(reinterpret_cast<PVOID volatile*>(&_state), nullptr, nullptr));
        }
        LeaveCriticalSection(&_cs);
        return cached;
    }

    void Close() {
        EnterCriticalSection(&_cs);
        auto* prev = static_cast<SoundDeckApoSharedState*>(
            InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(&_state), nullptr));
        if (prev != nullptr) {
            UnmapViewOfFile(prev);
        }
        if (_hMap != nullptr) {
            CloseHandle(_hMap);
            _hMap = nullptr;
        }
        _initialized = false;
        LeaveCriticalSection(&_cs);
    }

private:
    void OpenLocked() {
        SECURITY_ATTRIBUTES sa{};
        sa.nLength = sizeof(sa);
        sa.bInheritHandle = FALSE;
        PSECURITY_DESCRIPTOR pSd = nullptr;

        // Grant read/write (no WRITE_DAC/DELETE) to Authenticated Users, and full access to LocalService and SYSTEM
        // so SoundDeck.exe in Session 1 can open Global\ mapping created by audiodg.exe in Session 0 safely.
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:(A;;GRGW;;;AU)(A;;GA;;;LS)(A;;GA;;;SY)",
                SDDL_REVISION_1,
                &pSd,
                nullptr)) {
            sa.lpSecurityDescriptor = pSd;
        }

        const DWORD sizeBytes = static_cast<DWORD>(sizeof(SoundDeckApoSharedState));
        HANDLE hMap = CreateFileMappingW(
            INVALID_HANDLE_VALUE,
            pSd ? &sa : nullptr,
            PAGE_READWRITE,
            0,
            sizeBytes,
            SOUNDDECK_APO_SHM_GLOBAL);

        if (hMap == nullptr) {
            hMap = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, SOUNDDECK_APO_SHM_GLOBAL);
        }

        if (hMap == nullptr) {
            hMap = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, SOUNDDECK_APO_SHM_LOCAL);
        }

        if (hMap == nullptr) {
            hMap = CreateFileMappingW(
                INVALID_HANDLE_VALUE,
                pSd ? &sa : nullptr,
                PAGE_READWRITE,
                0,
                sizeBytes,
                SOUNDDECK_APO_SHM_LOCAL);
        }

        if (pSd != nullptr) {
            LocalFree(pSd);
        }

        if (hMap == nullptr) {
            return;
        }

        void* view = MapViewOfFile(hMap, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, sizeBytes);
        if (view == nullptr) {
            CloseHandle(hMap);
            return;
        }

        auto* st = static_cast<SoundDeckApoSharedState*>(view);
        volatile LONG* magicPtr = reinterpret_cast<volatile LONG*>(&st->magic);
        for (int attempt = 0; attempt < 50; ++attempt) {
            uint32_t curMagic = static_cast<uint32_t>(InterlockedCompareExchange(magicPtr, 0, 0));
            if (curMagic == SOUNDDECK_APO_MAGIC &&
                st->version == SOUNDDECK_APO_VERSION &&
                st->capacityFrames == SOUNDDECK_APO_CAPACITY_FRAMES) {
                break;
            }
            if (curMagic == SOUNDDECK_APO_MAGIC_INIT) {
                Sleep(1);
                continue;
            }
            if (InterlockedCompareExchange(magicPtr, static_cast<LONG>(SOUNDDECK_APO_MAGIC_INIT), static_cast<LONG>(curMagic))
                == static_cast<LONG>(curMagic)) {
                std::memset(
                    reinterpret_cast<uint8_t*>(st) + sizeof(uint32_t),
                    0,
                    sizeof(SoundDeckApoSharedState) - sizeof(uint32_t));
                st->capacityFrames = SOUNDDECK_APO_CAPACITY_FRAMES;
                st->sourceSampleRate = 48000;
                st->soundGain = 1.0f;
                st->micGain = 1.0f;
                st->version = SOUNDDECK_APO_VERSION;
                MemoryBarrier();
                InterlockedExchange(magicPtr, static_cast<LONG>(SOUNDDECK_APO_MAGIC));
                break;
            }
        }

        _hMap = hMap;
        InterlockedExchangePointer(reinterpret_cast<PVOID volatile*>(&_state), st);
        _initialized = true;
    }

    CRITICAL_SECTION _cs;
    HANDLE _hMap;
    SoundDeckApoSharedState* volatile _state;
    bool _initialized;
};

static SharedMemoryChannel g_sharedChannel;

// ---------------------------------------------------------------------------
// SoundDeck Capture APO COM Object (supports COM aggregation for audiodg.exe)
// ---------------------------------------------------------------------------

class CSoundDeckCaptureApo final
    : public INonDelegatingUnknown
    , public IAudioProcessingObject
    , public IAudioProcessingObjectRT
    , public IAudioProcessingObjectConfiguration
    , public IAudioSystemEffects2 {
public:
    explicit CSoundDeckCaptureApo(IUnknown* pUnkOuter)
        : _refCount(1)
        , _pUnkOuter(pUnkOuter ? pUnkOuter : reinterpret_cast<IUnknown*>(static_cast<INonDelegatingUnknown*>(this)))
        , _initialized(false)
        , _locked(false)
        , _sampleRate(48000)
        , _channels(2)
        , _localReadPos(0.0)
        , _synced(false)
        , _resyncFadeRemaining(0)
        , _shm(g_sharedChannel.GetOrOpen())
        , _childApo(nullptr)
        , _childConfig(nullptr)
        , _childRT(nullptr)
        , _childLocked(false)
        , _childOutBuffer(nullptr)
        , _childOutMaxFrames(0) {
        InterlockedIncrement(&g_dllRefCount);
    }

    ~CSoundDeckCaptureApo() {
        ReleaseChildApo();
        if (_locked && _shm != nullptr) {
            DecrementActiveInstancesSafe(reinterpret_cast<volatile LONG*>(&_shm->activeInstances));
        }
        InterlockedDecrement(&g_dllRefCount);
    }

    // INonDelegatingUnknown
    HRESULT STDMETHODCALLTYPE NonDelegatingQueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;

        if (IsEqualIID(riid, IID_IUnknown)) {
            *ppv = static_cast<INonDelegatingUnknown*>(this);
        } else if (IsEqualIID(riid, IID_IAudioProcessingObject_Local)) {
            *ppv = static_cast<IAudioProcessingObject*>(this);
        } else if (IsEqualIID(riid, IID_IAudioProcessingObjectRT_Local)) {
            *ppv = static_cast<IAudioProcessingObjectRT*>(this);
        } else if (IsEqualIID(riid, IID_IAudioProcessingObjectConfiguration_Local)) {
            *ppv = static_cast<IAudioProcessingObjectConfiguration*>(this);
        } else if (IsEqualIID(riid, IID_IAudioSystemEffects_Local)) {
            *ppv = static_cast<IAudioSystemEffects*>(static_cast<IAudioSystemEffects2*>(this));
        } else if (IsEqualIID(riid, IID_IAudioSystemEffects2_Local)) {
            *ppv = static_cast<IAudioSystemEffects2*>(this);
        } else {
            return E_NOINTERFACE;
        }

        reinterpret_cast<IUnknown*>(*ppv)->AddRef();
        return S_OK;
    }

    ULONG STDMETHODCALLTYPE NonDelegatingAddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&_refCount));
    }

    ULONG STDMETHODCALLTYPE NonDelegatingRelease() override {
        LONG c = InterlockedDecrement(&_refCount);
        if (c == 0) {
            delete this;
        }
        return static_cast<ULONG>(c);
    }

    // Delegating IUnknown (for COM Aggregation)
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        return _pUnkOuter->QueryInterface(riid, ppv);
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return _pUnkOuter->AddRef();
    }

    ULONG STDMETHODCALLTYPE Release() override {
        return _pUnkOuter->Release();
    }

    // IAudioProcessingObject
    HRESULT STDMETHODCALLTYPE Reset(void) override {
        _synced = false;
        _localReadPos = 0.0;
        if (_childApo != nullptr) {
            _childApo->Reset();
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetLatency(HNSTIME* pTime) override {
        if (!pTime) return E_POINTER;
        *pTime = 0;
        if (_childApo != nullptr) {
            _childApo->GetLatency(pTime);
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) override {
        if (!ppRegProps) return E_POINTER;
        *ppRegProps = nullptr;

        const size_t totalBytes = sizeof(APO_REG_PROPERTIES) + 4 * sizeof(IID);
        auto* props = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(totalBytes));
        if (!props) return E_OUTOFMEMORY;
        std::memset(props, 0, totalBytes);

        props->clsid = CLSID_SoundDeckCaptureApo;
        props->Flags = static_cast<APO_FLAG>(APO_FLAG_DEFAULT | APO_FLAG_INPLACE);
        wcsncpy(props->szFriendlyName, L"SoundDeck Capture Mixer APO", 255);
        wcsncpy(props->szCopyrightInfo, L"Copyright (C) 2026 SoundDeck", 255);
        props->u32MajorVersion = 1;
        props->u32MinorVersion = 0;
        props->u32MinInputConnections = 1;
        props->u32MaxInputConnections = 1;
        props->u32MinOutputConnections = 1;
        props->u32MaxOutputConnections = 1;
        props->u32MaxInstances = 0xFFFFFFFFU;
        props->u32NumAPOInterfaces = 5;
        props->iidAPOInterfaceList[0] = IID_IAudioProcessingObject_Local;
        props->iidAPOInterfaceList[1] = IID_IAudioProcessingObjectRT_Local;
        props->iidAPOInterfaceList[2] = IID_IAudioProcessingObjectConfiguration_Local;
        props->iidAPOInterfaceList[3] = IID_IAudioSystemEffects_Local;
        props->iidAPOInterfaceList[4] = IID_IAudioSystemEffects2_Local;

        *ppRegProps = props;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) override {
        if (_initialized) {
            return APOERR_ALREADY_INITIALIZED;
        }
        if ((pbyData == nullptr && cbDataSize != 0) || (pbyData != nullptr && cbDataSize == 0)) {
            return E_INVALIDARG;
        }
        if (pbyData != nullptr && cbDataSize >= sizeof(APOInitBaseStruct)) {
            auto* base = reinterpret_cast<const APOInitBaseStruct*>(pbyData);
            if (!IsEqualGUID(base->clsid, CLSID_SoundDeckCaptureApo)) {
                return APOERR_INVALID_APO_CLSID;
            }
        }
        _shm = g_sharedChannel.GetOrOpen();
        TryInitializeChildApo(cbDataSize, pbyData);
        _initialized = true;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE IsInputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedInputFormat,
        IAudioMediaType** ppSupportedInputFormat) override {
        if (_childApo != nullptr && ppSupportedInputFormat != nullptr) {
            IAudioMediaType* childSup = nullptr;
            HRESULT hr = _childApo->IsInputFormatSupported(pOppositeFormat, pRequestedInputFormat, &childSup);
            if (SUCCEEDED(hr) && childSup != nullptr) {
                UNCOMPRESSEDAUDIOFORMAT f{};
                bool compatible = SUCCEEDED(childSup->GetUncompressedAudioFormat(&f)) && IsFloat32Format(f);
                if (compatible && pOppositeFormat != nullptr) {
                    UNCOMPRESSEDAUDIOFORMAT opp{};
                    if (SUCCEEDED(pOppositeFormat->GetUncompressedAudioFormat(&opp))) {
                        compatible = (f.dwSamplesPerFrame == opp.dwSamplesPerFrame) &&
                            (std::fabs(f.fFramesPerSecond - opp.fFramesPerSecond) < 0.5f);
                    }
                }
                if (compatible) {
                    *ppSupportedInputFormat = childSup;
                    return hr;
                }
                childSup->Release();
            }
        }
        return NegotiateFormat(pOppositeFormat, pRequestedInputFormat, ppSupportedInputFormat);
    }

    HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedOutputFormat,
        IAudioMediaType** ppSupportedOutputFormat) override {
        if (_childApo != nullptr && ppSupportedOutputFormat != nullptr) {
            IAudioMediaType* childSup = nullptr;
            HRESULT hr = _childApo->IsOutputFormatSupported(pOppositeFormat, pRequestedOutputFormat, &childSup);
            if (SUCCEEDED(hr) && childSup != nullptr) {
                UNCOMPRESSEDAUDIOFORMAT f{};
                bool compatible = SUCCEEDED(childSup->GetUncompressedAudioFormat(&f)) && IsFloat32Format(f);
                if (compatible && pOppositeFormat != nullptr) {
                    UNCOMPRESSEDAUDIOFORMAT opp{};
                    if (SUCCEEDED(pOppositeFormat->GetUncompressedAudioFormat(&opp))) {
                        compatible = (f.dwSamplesPerFrame == opp.dwSamplesPerFrame) &&
                            (std::fabs(f.fFramesPerSecond - opp.fFramesPerSecond) < 0.5f);
                    }
                }
                if (compatible) {
                    *ppSupportedOutputFormat = childSup;
                    return hr;
                }
                childSup->Release();
            }
        }
        return NegotiateFormat(pOppositeFormat, pRequestedOutputFormat, ppSupportedOutputFormat);
    }

    HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) override {
        if (!pu32ChannelCount) return E_POINTER;
        if (!_locked) return APOERR_NOT_INITIALIZED;
        *pu32ChannelCount = _channels;
        return S_OK;
    }

    // IAudioProcessingObjectConfiguration
    HRESULT STDMETHODCALLTYPE LockForProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_DESCRIPTOR** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_DESCRIPTOR** ppOutputConnections) override {
        if (!_initialized) {
            _shm = g_sharedChannel.GetOrOpen();
            _initialized = true;
        }
        if (_locked) {
            return APOERR_APO_LOCKED;
        }
        if (u32NumInputConnections != 1 || u32NumOutputConnections != 1) {
            return APOERR_NUM_CONNECTIONS_INVALID;
        }
        if (!ppInputConnections || !ppOutputConnections || !ppInputConnections[0] || !ppOutputConnections[0]) {
            return E_POINTER;
        }
        if (!ppInputConnections[0]->pFormat || !ppOutputConnections[0]->pFormat) {
            return E_POINTER;
        }

        UNCOMPRESSEDAUDIOFORMAT inFmt{};
        UNCOMPRESSEDAUDIOFORMAT outFmt{};
        HRESULT hr = ppInputConnections[0]->pFormat->GetUncompressedAudioFormat(&inFmt);
        if (FAILED(hr)) return APOERR_FORMAT_NOT_SUPPORTED;
        hr = ppOutputConnections[0]->pFormat->GetUncompressedAudioFormat(&outFmt);
        if (FAILED(hr)) return APOERR_FORMAT_NOT_SUPPORTED;

        if (!IsFloat32Format(inFmt) || !IsFloat32Format(outFmt)) {
            return APOERR_FORMAT_NOT_SUPPORTED;
        }
        if (inFmt.dwSamplesPerFrame != outFmt.dwSamplesPerFrame ||
            std::fabs(inFmt.fFramesPerSecond - outFmt.fFramesPerSecond) >= 1.0f) {
            return APOERR_FORMAT_NOT_SUPPORTED;
        }

        _channels = inFmt.dwSamplesPerFrame;
        _sampleRate = static_cast<UINT32>(inFmt.fFramesPerSecond + 0.5f);
        _synced = false;
        _localReadPos = 0.0;
        _locked = true;

        LockChildApo(ppInputConnections[0], ppOutputConnections[0]);

        if (_shm == nullptr) {
            _shm = g_sharedChannel.GetOrOpen();
        }
        if (_shm != nullptr) {
            InterlockedIncrement(reinterpret_cast<volatile LONG*>(&_shm->activeInstances));
            _shm->apoSampleRate = _sampleRate;
            _shm->apoChannels = _channels;
        }
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE UnlockForProcess(void) override {
        if (!_locked) {
            return APOERR_ALREADY_UNLOCKED;
        }
        UnlockChildApo();
        _locked = false;
        _synced = false;
        _resyncFadeRemaining = 0;
        if (_shm != nullptr) {
            DecrementActiveInstancesSafe(reinterpret_cast<volatile LONG*>(&_shm->activeInstances));
        }
        return S_OK;
    }

    // IAudioProcessingObjectRT (real-time thread inside audiodg.exe — NO allocations, NO locks!)
    void STDMETHODCALLTYPE APOProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_PROPERTY** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_PROPERTY** ppOutputConnections) override {
        if (u32NumInputConnections < 1 || u32NumOutputConnections < 1 ||
            !ppInputConnections || !ppOutputConnections ||
            !ppInputConnections[0] || !ppOutputConnections[0]) {
            return;
        }

        APO_CONNECTION_PROPERTY* inConn = ppInputConnections[0];
        APO_CONNECTION_PROPERTY* outConn = ppOutputConnections[0];
        const UINT32 frames = inConn->u32ValidFrameCount;
        outConn->u32ValidFrameCount = frames;

        if (frames == 0) {
            outConn->u32BufferFlags = inConn->u32BufferFlags;
            return;
        }

        const float* inBuf = reinterpret_cast<const float*>(inConn->pBuffer);
        float* outBuf = reinterpret_cast<float*>(outConn->pBuffer);
        if (!inBuf || !outBuf) {
            outConn->u32BufferFlags = BUFFER_SILENT;
            return;
        }

        bool inSilent = (inConn->u32BufferFlags != BUFFER_VALID);
        const UINT32 ch = (_channels >= 1 && _channels <= 32) ? _channels : 1;
        const UINT32 totalSamples = frames * ch;

        // If an upstream Child APO (e.g. Equalizer APO / UniteFx) is wrapped, execute it FIRST
        // into our dedicated intermediate buffer so voice EQ/filters run BEFORE SoundDeck mixes soundboard audio.
        if (_childLocked && _childRT != nullptr && _childOutBuffer != nullptr && frames <= _childOutMaxFrames) {
            APO_CONNECTION_PROPERTY childOutProp{};
            childOutProp.pBuffer = reinterpret_cast<UINT_PTR>(_childOutBuffer);
            childOutProp.u32ValidFrameCount = frames;
            childOutProp.u32BufferFlags = inConn->u32BufferFlags;
            childOutProp.u32Signature = APO_CONNECTION_PROPERTY_SIGNATURE;
            APO_CONNECTION_PROPERTY* pChildOut = &childOutProp;
            _childRT->APOProcess(1, ppInputConnections, 1, &pChildOut);
            inBuf = _childOutBuffer;
            inSilent = (childOutProp.u32BufferFlags != BUFFER_VALID);
            if (_shm != nullptr && _shm->magic == SOUNDDECK_APO_MAGIC) {
                InterlockedIncrement(reinterpret_cast<volatile LONG*>(&_shm->childProcessCount));
            }
        }

        SoundDeckApoSharedState* shm = _shm;
        const uint32_t cap = (shm != nullptr) ? shm->capacityFrames : 0;
        if (shm == nullptr || shm->magic != SOUNDDECK_APO_MAGIC || cap == 0 || cap > SOUNDDECK_APO_CAPACITY_FRAMES) {
            if (!inSilent) {
                for (UINT32 i = 0; i < totalSamples; ++i) {
                    outBuf[i] = SanitizeSample(inBuf[i]);
                }
            }
            outConn->u32BufferFlags = inSilent ? BUFFER_SILENT : BUFFER_VALID;
            return;
        }

        const int64_t nowMs = static_cast<int64_t>(GetTickCount64());
        shm->lastApoTickMs = nowMs;
        shm->apoSampleRate = _sampleRate;
        shm->apoChannels = ch;

        const int64_t prodTick = shm->lastProducerTickMs;
        const uint32_t flags = shm->flags;
        const bool producerAlive = (prodTick > 0) && ((nowMs - prodTick) <= 500) && ((nowMs - prodTick) >= -500);
        const bool mixEnabled = producerAlive && ((flags & SOUNDDECK_APO_FLAG_MIX_ENABLE) != 0);
        const bool micMuted = producerAlive && ((flags & SOUNDDECK_APO_FLAG_MIC_MUTE) != 0);
        const uint32_t micChMode = producerAlive
            ? ((flags & SOUNDDECK_APO_FLAG_MIC_CH_MASK) >> SOUNDDECK_APO_FLAG_MIC_CH_SHIFT)
            : 0U;

        const float requestedMicGain = producerAlive ? ClampGain(shm->micGain) : 1.0f;
        const bool unityMicGain = std::fabs(requestedMicGain - 1.0f) < 0.001f;

        if (!mixEnabled && !micMuted && micChMode == 0U && unityMicGain) {
            float micPeak = 0.0f;
            if (!inSilent) {
                for (UINT32 i = 0; i < totalSamples; ++i) {
                    float s = SanitizeSample(inBuf[i]);
                    outBuf[i] = s;
                    float a = s < 0.0f ? -s : s;
                    if (a > micPeak) micPeak = a;
                }
            }
            shm->micPeak = micPeak;
            shm->outputPeak = micPeak;
            outConn->u32BufferFlags = inSilent ? BUFFER_SILENT : BUFFER_VALID;
            _synced = false;
            _resyncFadeRemaining = 0;
            return;
        }

        const float micGain = micMuted ? 0.0f : ClampGain(shm->micGain);
        const float soundGain = mixEnabled ? ClampGain(shm->soundGain) : 0.0f;
        const uint32_t srcRate = (shm->sourceSampleRate >= 8000 && shm->sourceSampleRate <= 384000)
            ? shm->sourceSampleRate : 48000;
        const double baseStep = static_cast<double>(srcRate) / static_cast<double>(_sampleRate > 0 ? _sampleRate : 48000);

        MemoryBarrier();
        const int64_t writeFrame = shm->writeFrame;

        const double minLagFrames = static_cast<double>(srcRate) * 0.004;
        const double targetLagFrames = static_cast<double>(srcRate) * 0.025;
        const double maxLagFrames = static_cast<double>(srcRate) * 0.12;
        double lag = static_cast<double>(writeFrame) - _localReadPos;
        const double neededFrames = static_cast<double>(frames) * baseStep;

        if (!_synced || lag < 0.0 || lag > maxLagFrames ||
            (soundGain > 0.0001f && lag < minLagFrames && lag < neededFrames)) {
            double target = static_cast<double>(writeFrame) - targetLagFrames;
            if (target < 0.0) target = 0.0;
            _localReadPos = target;
            _synced = true;
            _resyncFadeRemaining = 128;
            lag = static_cast<double>(writeFrame) - _localReadPos;
        }

        // Gentle proportional drift compensation (+-0.25%) to track hardware audio clock vs CPU QPC
        // without hard skips or pinning at underrun.
        double drift = (lag - targetLagFrames) / (static_cast<double>(srcRate) * 4.0);
        if (drift > 0.0025) drift = 0.0025;
        else if (drift < -0.0025) drift = -0.0025;
        const double effStep = baseStep * (1.0 + drift);

        float micPeak = 0.0f;
        float outPeak = 0.0f;
        bool hasNonSilentOutput = false;

        for (UINT32 f = 0; f < frames; ++f) {
            float sndL = 0.0f;
            float sndR = 0.0f;
            if (soundGain > 0.0001f) {
                int64_t f0 = static_cast<int64_t>(_localReadPos);
                if (f0 >= 0 && (f0 + 1) < writeFrame) {
                    float frac = static_cast<float>(_localReadPos - static_cast<double>(f0));
                    uint32_t i0 = static_cast<uint32_t>(static_cast<uint64_t>(f0) % cap) * 2U;
                    uint32_t i1 = static_cast<uint32_t>(static_cast<uint64_t>(f0 + 1) % cap) * 2U;
                    float s0L = SanitizeSample(shm->samples[i0]);
                    float s1L = SanitizeSample(shm->samples[i1]);
                    float s0R = SanitizeSample(shm->samples[i0 + 1]);
                    float s1R = SanitizeSample(shm->samples[i1 + 1]);
                    sndL = (s0L + (s1L - s0L) * frac) * soundGain;
                    sndR = (s0R + (s1R - s0R) * frac) * soundGain;
                    if (_resyncFadeRemaining > 0) {
                        float env = static_cast<float>(128 - _resyncFadeRemaining) / 128.0f;
                        sndL *= env;
                        sndR *= env;
                        --_resyncFadeRemaining;
                    }
                    _localReadPos += effStep;
                    if (sndL != 0.0f || sndR != 0.0f) {
                        hasNonSilentOutput = true;
                    }
                }
            }

            const UINT32 base = f * ch;
            if (ch == 1) {
                float rawMic = (!inSilent && !micMuted) ? SanitizeSample(inBuf[base]) : 0.0f;
                float ma = rawMic < 0.0f ? -rawMic : rawMic;
                if (ma > micPeak) micPeak = ma;

                float micSample = rawMic * micGain;
                float mixed = SoftLimitSample(micSample + (sndL + sndR) * 0.5f);
                outBuf[base] = mixed;

                float oa = mixed < 0.0f ? -mixed : mixed;
                if (oa > outPeak) outPeak = oa;
                if (oa > 0.0f) hasNonSilentOutput = true;
            } else {
                float rawL = (!inSilent && !micMuted) ? SanitizeSample(inBuf[base]) : 0.0f;
                float rawR = (!inSilent && !micMuted) ? SanitizeSample(inBuf[base + 1]) : 0.0f;
                float mappedL = rawL;
                float mappedR = rawR;
                if (micChMode == 1U) {
                    float mono = 0.5f * (rawL + rawR);
                    mappedL = mono;
                    mappedR = mono;
                } else if (micChMode == 2U) {
                    mappedL = rawL;
                    mappedR = rawL;
                } else if (micChMode == 3U) {
                    mappedL = rawR;
                    mappedR = rawR;
                }

                for (UINT32 c = 0; c < ch; ++c) {
                    float preGainMic;
                    if (c == 0) {
                        preGainMic = mappedL;
                    } else if (c == 1) {
                        preGainMic = mappedR;
                    } else {
                        preGainMic = (!inSilent && !micMuted) ? SanitizeSample(inBuf[base + c]) : 0.0f;
                    }
                    float ma = preGainMic < 0.0f ? -preGainMic : preGainMic;
                    if (ma > micPeak) micPeak = ma;

                    float micSample = preGainMic * micGain;
                    float snd = (c == 0) ? sndL : ((c == 1) ? sndR : 0.0f);
                    float mixed = SoftLimitSample(micSample + snd);
                    outBuf[base + c] = mixed;

                    float oa = mixed < 0.0f ? -mixed : mixed;
                    if (oa > outPeak) outPeak = oa;
                    if (oa > 0.0f) hasNonSilentOutput = true;
                }
            }
        }

        shm->readFrame = static_cast<int64_t>(_localReadPos);
        shm->micPeak = micPeak;
        shm->outputPeak = outPeak;
        outConn->u32BufferFlags = hasNonSilentOutput ? BUFFER_VALID : BUFFER_SILENT;
    }

    UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 u32OutputFrameCount) override {
        return u32OutputFrameCount;
    }

    UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 u32InputFrameCount) override {
        return u32InputFrameCount;
    }

    // IAudioSystemEffects2
    HRESULT STDMETHODCALLTYPE GetEffectsList(LPGUID* ppEffectsIds, UINT* pcEffects, HANDLE /*Event*/) override {
        if (!ppEffectsIds || !pcEffects) return E_POINTER;
        *ppEffectsIds = nullptr;
        *pcEffects = 0;
        return S_OK;
    }

private:
    HRESULT NegotiateFormat(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedFormat,
        IAudioMediaType** ppSupportedFormat) {
        if (!ppSupportedFormat) return E_POINTER;
        *ppSupportedFormat = nullptr;
        if (!pRequestedFormat) return E_POINTER;

        BOOL compressed = FALSE;
        if (FAILED(pRequestedFormat->IsCompressedFormat(&compressed)) || compressed) {
            return APOERR_FORMAT_NOT_SUPPORTED;
        }

        UNCOMPRESSEDAUDIOFORMAT req{};
        if (FAILED(pRequestedFormat->GetUncompressedAudioFormat(&req))) {
            return APOERR_FORMAT_NOT_SUPPORTED;
        }

        UNCOMPRESSEDAUDIOFORMAT target = req;
        target.guidFormatType = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT_Local;
        target.dwBytesPerSampleContainer = 4;
        target.dwValidBitsPerSample = 32;

        if (pOppositeFormat != nullptr) {
            UNCOMPRESSEDAUDIOFORMAT opp{};
            if (SUCCEEDED(pOppositeFormat->GetUncompressedAudioFormat(&opp))) {
                target.dwSamplesPerFrame = opp.dwSamplesPerFrame;
                target.fFramesPerSecond = opp.fFramesPerSecond;
                target.dwChannelMask = opp.dwChannelMask;
            }
        }

        if (target.dwChannelMask == 0) {
            target.dwChannelMask = DefaultChannelMask(target.dwSamplesPerFrame);
        }

        if (target.dwSamplesPerFrame < 1 || target.dwSamplesPerFrame > 32 ||
            target.fFramesPerSecond < 8000.0f || target.fFramesPerSecond > 384000.0f) {
            return APOERR_FORMAT_NOT_SUPPORTED;
        }

        bool exactMatch = IsFloat32Format(req) &&
            req.dwSamplesPerFrame == target.dwSamplesPerFrame &&
            std::fabs(req.fFramesPerSecond - target.fFramesPerSecond) < 0.5f;

        if (exactMatch) {
            pRequestedFormat->AddRef();
            *ppSupportedFormat = pRequestedFormat;
            return S_OK;
        }

        auto* suggested = new (std::nothrow) CSimpleAudioMediaType(target);
        if (!suggested) return E_OUTOFMEMORY;
        *ppSupportedFormat = suggested;
        return S_FALSE;
    }

    void ReportChildStatus(uint32_t status, HRESULT hr) {
        if (_shm != nullptr && _shm->magic == SOUNDDECK_APO_MAGIC) {
            _shm->childStatus = status;
            _shm->childLastHr = static_cast<int32_t>(hr);
        }
    }

    bool ExtractEndpointGuidFromInit(const APOInitSystemEffects* init1, wchar_t* outGuid, size_t outCap) {
        if (init1 == nullptr || outGuid == nullptr || outCap < 39) return false;
        outGuid[0] = L'\0';

        if (init1->pAPOEndpointProperties != nullptr) {
            PROPVARIANT var;
            PropVariantInit(&var);
            HRESULT hr = init1->pAPOEndpointProperties->GetValue(PKEY_AudioEndpoint_GUID_Local, &var);
            if (SUCCEEDED(hr) && var.vt == VT_LPWSTR && var.pwszVal != nullptr && var.pwszVal[0] != L'\0') {
                bool ok = ExtractBraceGuidW(var.pwszVal, outGuid, outCap);
                PropVariantClear(&var);
                if (ok) return true;
            } else {
                PropVariantClear(&var);
            }
        }

        if (init1->pDeviceCollection != nullptr) {
            UINT count = 0;
            if (SUCCEEDED(init1->pDeviceCollection->GetCount(&count)) && count > 0) {
                IMMDevice* dev = nullptr;
                if (SUCCEEDED(init1->pDeviceCollection->Item(0, &dev)) && dev != nullptr) {
                    LPWSTR devId = nullptr;
                    bool ok = false;
                    if (SUCCEEDED(dev->GetId(&devId)) && devId != nullptr) {
                        ok = ExtractBraceGuidW(devId, outGuid, outCap);
                        CoTaskMemFree(devId);
                    }
                    dev->Release();
                    if (ok) return true;
                }
            }
        }
        return false;
    }

    void TryInitializeChildApo(UINT32 cbDataSize, BYTE* pbyData) {
        if (g_childInitDepth > 0 || pbyData == nullptr || cbDataSize < sizeof(APOInitSystemEffects)) {
            return;
        }
        if (cbDataSize >= sizeof(APOInitSystemEffects2)) {
            auto* init2 = reinterpret_cast<const APOInitSystemEffects2*>(pbyData);
            if (init2->InitializeForDiscoveryOnly != FALSE) {
                return;
            }
        }
        auto* init1 = reinterpret_cast<const APOInitSystemEffects*>(pbyData);

        wchar_t endpointGuid[96]{};
        if (!ExtractEndpointGuidFromInit(init1, endpointGuid, 96)) {
            ReportChildStatus(1U, E_FAIL);
            return;
        }

        // Build registry path using explicit wide-string helpers (NEVER _snwprintf("%s") which expects char* under UCRT C99!)
        wchar_t childKeyPath[256]{};
        CopyWideSafe(childKeyPath, 256, SOUNDDECK_CHILD_APOS_REGKEY);
        AppendWideSafe(childKeyPath, 256, L"\\");
        AppendWideSafe(childKeyPath, 256, endpointGuid);

        wchar_t childClsidStr[80]{};
        if (!ReadRegStringW(HKEY_LOCAL_MACHINE, childKeyPath, L"ChildClsid", childClsidStr, 80)) {
            ReportChildStatus(2U, S_OK);
            return;
        }

        // Top-level ownership check: only wrap ChildClsid if SoundDeck is still the active APO
        // in OriginalSlot (prevents recursion/double-EQ if Equalizer APO later wraps SoundDeck).
        wchar_t slotName[80]{};
        if (!ReadRegStringW(HKEY_LOCAL_MACHINE, childKeyPath, L"OriginalSlot", slotName, 80)) {
            CopyWideSafe(slotName, 80, L"{d04e05a6-594b-4fb6-a80d-01af5eed7d1d},1");
        }
        wchar_t fxKeyPath[256]{};
        CopyWideSafe(fxKeyPath, 256, SOUNDDECK_CAPTURE_DEVICES_REGKEY);
        AppendWideSafe(fxKeyPath, 256, L"\\");
        AppendWideSafe(fxKeyPath, 256, endpointGuid);
        AppendWideSafe(fxKeyPath, 256, L"\\FxProperties");

        wchar_t activeSlotClsid[80]{};
        if (!ReadRegStringW(HKEY_LOCAL_MACHINE, fxKeyPath, slotName, activeSlotClsid, 80) ||
            _wcsicmp(activeSlotClsid, SOUNDDECK_CLSID_WSTR) != 0) {
            ReportChildStatus(3U, S_FALSE);
            return;
        }

        CLSID childClsid{};
        HRESULT hr = CLSIDFromString(childClsidStr, &childClsid);
        if (FAILED(hr) || IsEqualGUID(childClsid, CLSID_SoundDeckCaptureApo)) {
            ReportChildStatus(4U, hr);
            return;
        }

        ++g_childInitDepth;
        IAudioProcessingObject* childApo = nullptr;
        IAudioProcessingObjectConfiguration* childCfg = nullptr;
        IAudioProcessingObjectRT* childRT = nullptr;

        hr = CoCreateInstance(
            childClsid,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_IAudioProcessingObject_Local,
            reinterpret_cast<void**>(&childApo));
        if (FAILED(hr) || childApo == nullptr) {
            --g_childInitDepth;
            ReportChildStatus(4U, hr);
            return;
        }

        hr = childApo->QueryInterface(IID_IAudioProcessingObjectConfiguration_Local, reinterpret_cast<void**>(&childCfg));
        if (SUCCEEDED(hr) && childCfg != nullptr) {
            hr = childApo->QueryInterface(IID_IAudioProcessingObjectRT_Local, reinterpret_cast<void**>(&childRT));
        }
        if (FAILED(hr) || childCfg == nullptr || childRT == nullptr) {
            --g_childInitDepth;
            if (childRT != nullptr) childRT->Release();
            if (childCfg != nullptr) childCfg->Release();
            childApo->Release();
            ReportChildStatus(5U, hr);
            return;
        }

        auto* initCopy = new (std::nothrow) BYTE[cbDataSize];
        if (initCopy != nullptr) {
            std::memcpy(initCopy, pbyData, cbDataSize);
            reinterpret_cast<APOInitBaseStruct*>(initCopy)->clsid = childClsid;
            hr = childApo->Initialize(cbDataSize, initCopy);
            delete[] initCopy;

            // Classic LFX APOs (such as Equalizer APO) reject APOInitSystemEffects2/3 (88+ bytes)
            // with E_INVALIDARG (0x80070057) and require a 56-byte APOInitSystemEffects struct.
            if (FAILED(hr) && cbDataSize > sizeof(APOInitSystemEffects)) {
                APOInitSystemEffects v1{};
                std::memcpy(&v1, pbyData, sizeof(APOInitSystemEffects));
                v1.APOInit.cbSize = sizeof(APOInitSystemEffects);
                v1.APOInit.clsid = childClsid;
                hr = childApo->Initialize(sizeof(APOInitSystemEffects), reinterpret_cast<BYTE*>(&v1));
            }
        } else {
            hr = E_OUTOFMEMORY;
        }
        --g_childInitDepth;

        if (SUCCEEDED(hr)) {
            _childApo = childApo;
            _childConfig = childCfg;
            _childRT = childRT;
            ReportChildStatus(7U, S_OK);
        } else {
            childRT->Release();
            childCfg->Release();
            childApo->Release();
            ReportChildStatus(6U, hr);
        }
    }

    void LockChildApo(APO_CONNECTION_DESCRIPTOR* inDesc, APO_CONNECTION_DESCRIPTOR* outDesc) {
        UnlockChildApo();
        if (_childConfig == nullptr || inDesc == nullptr || outDesc == nullptr) {
            return;
        }
        UINT32 maxFrames = inDesc->u32MaxFrameCount;
        if (outDesc->u32MaxFrameCount > maxFrames) maxFrames = outDesc->u32MaxFrameCount;
        if (maxFrames < 4096U) maxFrames = 4096U;
        if (maxFrames > 262144U) maxFrames = 262144U;

        const size_t totalFloats = static_cast<size_t>(maxFrames) * static_cast<size_t>(_channels);
        float* buf = new (std::nothrow) float[totalFloats];
        if (buf == nullptr) {
            ReportChildStatus(8U, E_OUTOFMEMORY);
            return;
        }
        std::memset(buf, 0, totalFloats * sizeof(float));

        APO_CONNECTION_DESCRIPTOR childOutDesc = *outDesc;
        childOutDesc.Type = APO_CONNECTION_BUFFER_TYPE_EXTERNAL;
        childOutDesc.pBuffer = reinterpret_cast<UINT_PTR>(buf);
        childOutDesc.u32MaxFrameCount = maxFrames;
        childOutDesc.u32Signature = APO_CONNECTION_DESCRIPTOR_SIGNATURE;

        APO_CONNECTION_DESCRIPTOR* pIn = inDesc;
        APO_CONNECTION_DESCRIPTOR* pOut = &childOutDesc;
        HRESULT hr = _childConfig->LockForProcess(1, &pIn, 1, &pOut);
        if (SUCCEEDED(hr)) {
            _childOutBuffer = buf;
            _childOutMaxFrames = maxFrames;
            _childLocked = true;
            ReportChildStatus(9U, S_OK);
        } else {
            delete[] buf;
            ReportChildStatus(8U, hr);
        }
    }

    void UnlockChildApo() {
        if (_childLocked && _childConfig != nullptr) {
            _childConfig->UnlockForProcess();
        }
        _childLocked = false;
        _childOutMaxFrames = 0;
        if (_childOutBuffer != nullptr) {
            delete[] _childOutBuffer;
            _childOutBuffer = nullptr;
        }
    }

    void ReleaseChildApo() {
        UnlockChildApo();
        if (_childRT != nullptr) {
            _childRT->Release();
            _childRT = nullptr;
        }
        if (_childConfig != nullptr) {
            _childConfig->Release();
            _childConfig = nullptr;
        }
        if (_childApo != nullptr) {
            _childApo->Release();
            _childApo = nullptr;
        }
    }

    volatile LONG _refCount;
    IUnknown* _pUnkOuter;
    bool _initialized;
    bool _locked;
    UINT32 _sampleRate;
    UINT32 _channels;
    double _localReadPos;
    bool _synced;
    UINT32 _resyncFadeRemaining;
    SoundDeckApoSharedState* _shm;
    IAudioProcessingObject* _childApo;
    IAudioProcessingObjectConfiguration* _childConfig;
    IAudioProcessingObjectRT* _childRT;
    bool _childLocked;
    float* _childOutBuffer;
    UINT32 _childOutMaxFrames;
};

// ---------------------------------------------------------------------------
// COM Class Factory & DLL Entry Points
// ---------------------------------------------------------------------------

class CSoundDeckApoClassFactory final : public IClassFactory {
public:
    CSoundDeckApoClassFactory() : _refCount(1) {
        InterlockedIncrement(&g_dllRefCount);
    }

    ~CSoundDeckApoClassFactory() {
        InterlockedDecrement(&g_dllRefCount);
    }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory)) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return static_cast<ULONG>(InterlockedIncrement(&_refCount));
    }

    ULONG STDMETHODCALLTYPE Release() override {
        LONG c = InterlockedDecrement(&_refCount);
        if (c == 0) {
            delete this;
        }
        return static_cast<ULONG>(c);
    }

    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter != nullptr && !IsEqualIID(riid, IID_IUnknown)) {
            return E_NOINTERFACE;
        }

        auto* apo = new (std::nothrow) CSoundDeckCaptureApo(pUnkOuter);
        if (!apo) return E_OUTOFMEMORY;

        HRESULT hr = apo->NonDelegatingQueryInterface(riid, ppv);
        apo->NonDelegatingRelease();
        return hr;
    }

    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override {
        if (fLock) {
            InterlockedIncrement(&g_dllRefCount);
        } else {
            InterlockedDecrement(&g_dllRefCount);
        }
        return S_OK;
    }

private:
    volatile LONG _refCount;
};

static const wchar_t* const kClsidString = L"{7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301}";
static const wchar_t* const kApoInterfaces[5] = {
    L"{FD7F2B29-24D0-4B5C-B177-592C39F9CA10}", // IAudioProcessingObject
    L"{9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C}", // IAudioProcessingObjectRT
    L"{0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8}", // IAudioProcessingObjectConfiguration
    L"{5FA00F27-ADD6-499A-8A9D-6B98521FA75B}", // IAudioSystemEffects
    L"{BAFE99D2-7436-44CE-9E0E-4D89AFBFFF56}"  // IAudioSystemEffects2
};

static HRESULT SetRegString(HKEY root, const wchar_t* subKey, const wchar_t* name, const wchar_t* value) {
    HKEY hKey = nullptr;
    LONG rc = RegCreateKeyExW(root, subKey, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    rc = RegSetValueExW(hKey, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value),
                        static_cast<DWORD>((wcslen(value) + 1) * sizeof(wchar_t)));
    RegCloseKey(hKey);
    return HRESULT_FROM_WIN32(rc);
}

static HRESULT SetRegDword(HKEY root, const wchar_t* subKey, const wchar_t* name, DWORD value) {
    HKEY hKey = nullptr;
    LONG rc = RegCreateKeyExW(root, subKey, 0, nullptr, 0, KEY_WRITE | KEY_WOW64_64KEY, nullptr, &hKey, nullptr);
    if (rc != ERROR_SUCCESS) return HRESULT_FROM_WIN32(rc);
    rc = RegSetValueExW(hKey, name, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&value), sizeof(DWORD));
    RegCloseKey(hKey);
    return HRESULT_FROM_WIN32(rc);
}

extern "C" {

BOOL WINAPI DllMain(HINSTANCE hinstDLL, DWORD fdwReason, LPVOID lpvReserved) {
    if (fdwReason == DLL_PROCESS_ATTACH) {
        g_hModule = hinstDLL;
        DisableThreadLibraryCalls(hinstDLL);
    } else if (fdwReason == DLL_PROCESS_DETACH) {
        if (lpvReserved != nullptr) {
            InterlockedExchange(&g_processDetaching, 1);
        } else {
            g_sharedChannel.Close();
        }
    }
    return TRUE;
}

HRESULT STDAPICALLTYPE DllCanUnloadNow(void) {
    return (g_dllRefCount == 0) ? S_OK : S_FALSE;
}

HRESULT STDAPICALLTYPE DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (!IsEqualCLSID(rclsid, CLSID_SoundDeckCaptureApo)) {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    auto* factory = new (std::nothrow) CSoundDeckApoClassFactory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

HRESULT STDAPICALLTYPE DllRegisterServer(void) {
    wchar_t modulePath[MAX_PATH] = {};
    DWORD pathLen = GetModuleFileNameW(g_hModule, modulePath, MAX_PATH);
    if (pathLen == 0 || pathLen >= MAX_PATH) {
        return HRESULT_FROM_WIN32(pathLen == 0 ? GetLastError() : ERROR_INSUFFICIENT_BUFFER);
    }

    wchar_t clsidPath[256] = {};
    wchar_t inprocPath[256] = {};
    wchar_t apoPath[256] = {};

    wcscpy(clsidPath, L"SOFTWARE\\Classes\\CLSID\\");
    wcscat(clsidPath, kClsidString);
    wcscpy(inprocPath, clsidPath);
    wcscat(inprocPath, L"\\InprocServer32");

    wcscpy(apoPath, L"SOFTWARE\\Classes\\AudioEngine\\AudioProcessingObjects\\");
    wcscat(apoPath, kClsidString);

    HRESULT hr = SetRegString(HKEY_LOCAL_MACHINE, clsidPath, nullptr, L"SoundDeck Capture Mixer APO");
    if (FAILED(hr)) return hr;
    hr = SetRegString(HKEY_LOCAL_MACHINE, inprocPath, nullptr, modulePath);
    if (FAILED(hr)) return hr;
    hr = SetRegString(HKEY_LOCAL_MACHINE, inprocPath, L"ThreadingModel", L"Both");
    if (FAILED(hr)) return hr;

    hr = SetRegString(HKEY_LOCAL_MACHINE, apoPath, L"FriendlyName", L"SoundDeck Capture Mixer APO");
    if (FAILED(hr)) return hr;
    hr = SetRegString(HKEY_LOCAL_MACHINE, apoPath, L"Copyright", L"Copyright (C) 2026 SoundDeck");
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MajorVersion", 1);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MinorVersion", 0);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"Flags", static_cast<DWORD>(APO_FLAG_DEFAULT | APO_FLAG_INPLACE));
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MinInputConnections", 1);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MaxInputConnections", 1);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MinOutputConnections", 1);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MaxOutputConnections", 1);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"MaxInstances", 0xFFFFFFFFU);
    if (FAILED(hr)) return hr;
    hr = SetRegDword(HKEY_LOCAL_MACHINE, apoPath, L"NumAPOInterfaces", 5);
    if (FAILED(hr)) return hr;
    for (int i = 0; i < 5; ++i) {
        wchar_t valName[32] = {};
        wsprintfW(valName, L"APOInterface%d", i);
        hr = SetRegString(HKEY_LOCAL_MACHINE, apoPath, valName, kApoInterfaces[i]);
        if (FAILED(hr)) return hr;
    }
    return S_OK;
}

HRESULT STDAPICALLTYPE DllUnregisterServer(void) {
    wchar_t clsidPath[256] = {};
    wchar_t apoPath[256] = {};
    wcscpy(clsidPath, L"SOFTWARE\\Classes\\CLSID\\");
    wcscat(clsidPath, kClsidString);
    wcscpy(apoPath, L"SOFTWARE\\Classes\\AudioEngine\\AudioProcessingObjects\\");
    wcscat(apoPath, kClsidString);

    LONG r1 = RegDeleteTreeW(HKEY_LOCAL_MACHINE, clsidPath);
    LONG r2 = RegDeleteTreeW(HKEY_LOCAL_MACHINE, apoPath);
    if (r1 != ERROR_SUCCESS && r1 != ERROR_FILE_NOT_FOUND) return HRESULT_FROM_WIN32(r1);
    if (r2 != ERROR_SUCCESS && r2 != ERROR_FILE_NOT_FOUND) return HRESULT_FROM_WIN32(r2);
    return S_OK;
}

} // extern "C"
