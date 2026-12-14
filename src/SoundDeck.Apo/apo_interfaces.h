#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include <windows.h>
#include <unknwn.h>
#include <objbase.h>
#include <mmreg.h>
#include <mmdeviceapi.h>
#include <propsys.h>
#include <audioapotypes.h>
#include <cstdint>

// ---------------------------------------------------------------------------
// Exact Microsoft Windows SDK APO definitions (from audiomediatype.h &
// audioenginebaseapo.h) so SoundDeckApo builds cleanly with MinGW/LLVM/MSVC
// without requiring the Windows Driver Kit (WDK).
// ---------------------------------------------------------------------------

#define APOERR_ALREADY_INITIALIZED          ((HRESULT)0x887D0001L)
#define APOERR_NOT_INITIALIZED              ((HRESULT)0x887D0002L)
#define APOERR_FORMAT_NOT_SUPPORTED         ((HRESULT)0x887D0003L)
#define APOERR_INVALID_APO_CLSID            ((HRESULT)0x887D0004L)
#define APOERR_BUFFERS_OVERLAP              ((HRESULT)0x887D0005L)
#define APOERR_ALREADY_UNLOCKED             ((HRESULT)0x887D0006L)
#define APOERR_NUM_CONNECTIONS_INVALID      ((HRESULT)0x887D0007L)
#define APOERR_INVALID_OUTPUT_MAXFRAMECOUNT ((HRESULT)0x887D0008L)
#define APOERR_INVALID_CONNECTION_FORMAT    ((HRESULT)0x887D0009L)
#define APOERR_APO_LOCKED                   ((HRESULT)0x887D000AL)

#define APO_CONNECTION_DESCRIPTOR_SIGNATURE 0x41434453U // 'ACDS'
#define APO_CONNECTION_PROPERTY_SIGNATURE   0x41435053U // 'ACPS'

#define AUDIOMEDIATYPE_EQUAL_FORMAT_TYPES     0x00000002U
#define AUDIOMEDIATYPE_EQUAL_FORMAT_DATA      0x00000004U
#define AUDIOMEDIATYPE_EQUAL_FORMAT_USER_DATA 0x00000008U

typedef struct _UNCOMPRESSEDAUDIOFORMAT {
    GUID  guidFormatType;
    DWORD dwSamplesPerFrame;
    DWORD dwBytesPerSampleContainer;
    DWORD dwValidBitsPerSample;
    FLOAT fFramesPerSecond;
    DWORD dwChannelMask;
} UNCOMPRESSEDAUDIOFORMAT;

// {4E997F73-B71F-4798-873B-ED7DFCF15B4D}
static const GUID IID_IAudioMediaType_Local =
    { 0x4e997f73, 0xb71f, 0x4798, { 0x87, 0x3b, 0xed, 0x7d, 0xfc, 0xf1, 0x5b, 0x4d } };

// {9E1D6A6D-DDBC-4E95-A4C7-AD64BA37846C}
static const GUID IID_IAudioProcessingObjectRT_Local =
    { 0x9e1d6a6d, 0xddbc, 0x4e95, { 0xa4, 0xc7, 0xad, 0x64, 0xba, 0x37, 0x84, 0x6c } };

// {0E5ED805-ABA6-49C3-8F9A-2B8C889C4FA8}
static const GUID IID_IAudioProcessingObjectConfiguration_Local =
    { 0x0e5ed805, 0xaba6, 0x49c3, { 0x8f, 0x9a, 0x2b, 0x8c, 0x88, 0x9c, 0x4f, 0xa8 } };

// {FD7F2B29-24D0-4B5C-B177-592C39F9CA10}
static const GUID IID_IAudioProcessingObject_Local =
    { 0xfd7f2b29, 0x24d0, 0x4b5c, { 0xb1, 0x77, 0x59, 0x2c, 0x39, 0xf9, 0xca, 0x10 } };

// {5FA00F27-ADD6-499A-8A9D-6B98521FA75B}
static const GUID IID_IAudioSystemEffects_Local =
    { 0x5fa00f27, 0xadd6, 0x499a, { 0x8a, 0x9d, 0x6b, 0x98, 0x52, 0x1f, 0xa7, 0x5b } };

// {BAFE99D2-7436-44CE-9E0E-4D89AFBFFF56}
static const GUID IID_IAudioSystemEffects2_Local =
    { 0xbafe99d2, 0x7436, 0x44ce, { 0x9e, 0x0e, 0x4d, 0x89, 0xaf, 0xbf, 0xff, 0x56 } };

// {00000003-0000-0010-8000-00AA00389B71}
static const GUID KSDATAFORMAT_SUBTYPE_IEEE_FLOAT_Local =
    { 0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } };

// SoundDeck Capture APO CLSID: {7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301}
static const GUID CLSID_SoundDeckCaptureApo =
    { 0x7e4a9d21, 0x6c38, 0x4f15, { 0x9b, 0x2e, 0x51, 0xc8, 0xa0, 0xd4, 0xf3, 0x01 } };

// PKEY_AudioEndpoint_GUID: {1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E}, 4
static const PROPERTYKEY PKEY_AudioEndpoint_GUID_Local = {
    { 0x1da5d803, 0xd492, 0x4edd, { 0x8c, 0x23, 0xe0, 0xc0, 0xff, 0xee, 0x7f, 0x0e } }, 4
};

static const wchar_t* const SOUNDDECK_CLSID_WSTR             = L"{7E4A9D21-6C38-4F15-9B2E-51C8A0D4F301}";
static const wchar_t* const SOUNDDECK_CHILD_APOS_REGKEY      = L"SOFTWARE\\SoundDeck\\ChildApos";
static const wchar_t* const SOUNDDECK_CAPTURE_DEVICES_REGKEY = L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\MMDevices\\Audio\\Capture";

// Exact vtable order from audiomediatype.h
struct IAudioMediaType : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE IsCompressedFormat(BOOL* pfCompressed) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsEqual(IAudioMediaType* pIAudioType, DWORD* pdwFlags) = 0;
    virtual const WAVEFORMATEX* STDMETHODCALLTYPE GetAudioFormat(void) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetUncompressedAudioFormat(UNCOMPRESSEDAUDIOFORMAT* pUncompressedAudioFormat) = 0;
};

typedef enum APO_CONNECTION_BUFFER_TYPE {
    APO_CONNECTION_BUFFER_TYPE_ALLOCATED = 0,
    APO_CONNECTION_BUFFER_TYPE_EXTERNAL  = 1,
    APO_CONNECTION_BUFFER_TYPE_DEPENDANT = 2
} APO_CONNECTION_BUFFER_TYPE;

typedef struct APO_CONNECTION_DESCRIPTOR {
    APO_CONNECTION_BUFFER_TYPE Type;
    UINT_PTR                   pBuffer;
    UINT32                     u32MaxFrameCount;
    IAudioMediaType*           pFormat;
    UINT32                     u32Signature;
} APO_CONNECTION_DESCRIPTOR;

typedef enum APO_FLAG {
    APO_FLAG_NONE                        = 0,
    APO_FLAG_INPLACE                     = 0x1,
    APO_FLAG_SAMPLESPERFRAME_MUST_MATCH  = 0x2,
    APO_FLAG_FRAMESPERSECOND_MUST_MATCH  = 0x4,
    APO_FLAG_BITSPERSAMPLE_MUST_MATCH    = 0x8,
    APO_FLAG_MIXER                       = 0x10,
    APO_FLAG_DEFAULT                     = (APO_FLAG_SAMPLESPERFRAME_MUST_MATCH |
                                            APO_FLAG_FRAMESPERSECOND_MUST_MATCH |
                                            APO_FLAG_BITSPERSAMPLE_MUST_MATCH)
} APO_FLAG;

typedef struct APO_REG_PROPERTIES {
    CLSID    clsid;
    APO_FLAG Flags;
    WCHAR    szFriendlyName[256];
    WCHAR    szCopyrightInfo[256];
    UINT32   u32MajorVersion;
    UINT32   u32MinorVersion;
    UINT32   u32MinInputConnections;
    UINT32   u32MaxInputConnections;
    UINT32   u32MinOutputConnections;
    UINT32   u32MaxOutputConnections;
    UINT32   u32MaxInstances;
    UINT32   u32NumAPOInterfaces;
    IID      iidAPOInterfaceList[1];
} APO_REG_PROPERTIES;

typedef struct APOInitBaseStruct {
    UINT32 cbSize;
    CLSID  clsid;
} APOInitBaseStruct;

typedef struct APOInitSystemEffects {
    APOInitBaseStruct    APOInit;
    IPropertyStore*      pAPOEndpointProperties;
    IPropertyStore*      pAPOSystemEffectsProperties;
    void*                pReserved;
    IMMDeviceCollection* pDeviceCollection;
} APOInitSystemEffects;

typedef struct APOInitSystemEffects2 {
    APOInitBaseStruct    APOInit;
    IPropertyStore*      pAPOEndpointProperties;
    IPropertyStore*      pAPOSystemEffectsProperties;
    void*                pReserved;
    IMMDeviceCollection* pDeviceCollection;
    UINT                 nSoftwareIoDeviceInCollection;
    UINT                 nSoftwareIoConnectorIndex;
    GUID                 AudioProcessingMode;
    BOOL                 InitializeForDiscoveryOnly;
} APOInitSystemEffects2;

// Exact vtable order from audioenginebaseapo.h
struct IAudioProcessingObjectRT : public IUnknown {
    virtual void STDMETHODCALLTYPE APOProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_PROPERTY** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_PROPERTY** ppOutputConnections) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 u32OutputFrameCount) = 0;
    virtual UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 u32InputFrameCount) = 0;
};

struct IAudioProcessingObjectConfiguration : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE LockForProcess(
        UINT32 u32NumInputConnections,
        APO_CONNECTION_DESCRIPTOR** ppInputConnections,
        UINT32 u32NumOutputConnections,
        APO_CONNECTION_DESCRIPTOR** ppOutputConnections) = 0;
    virtual HRESULT STDMETHODCALLTYPE UnlockForProcess(void) = 0;
};

struct IAudioProcessingObject : public IUnknown {
    virtual HRESULT STDMETHODCALLTYPE Reset(void) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetLatency(HNSTIME* pTime) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) = 0;
    virtual HRESULT STDMETHODCALLTYPE Initialize(UINT32 cbDataSize, BYTE* pbyData) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsInputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedInputFormat,
        IAudioMediaType** ppSupportedInputFormat) = 0;
    virtual HRESULT STDMETHODCALLTYPE IsOutputFormatSupported(
        IAudioMediaType* pOppositeFormat,
        IAudioMediaType* pRequestedOutputFormat,
        IAudioMediaType** ppSupportedOutputFormat) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetInputChannelCount(UINT32* pu32ChannelCount) = 0;
};

struct IAudioSystemEffects : public IUnknown {
};

struct IAudioSystemEffects2 : public IAudioSystemEffects {
    virtual HRESULT STDMETHODCALLTYPE GetEffectsList(
        LPGUID* ppEffectsIds,
        UINT* pcEffects,
        HANDLE Event) = 0;
};

// ---------------------------------------------------------------------------
// Shared Memory IPC Layout between SoundDeck.exe (producer) and SoundDeckApo.dll
// (consumer running inside audiodg.exe).
// ---------------------------------------------------------------------------

static const uint32_t SOUNDDECK_APO_MAGIC           = 0x53444150U; // 'SDAP'
static const uint32_t SOUNDDECK_APO_VERSION         = 1U;
static const uint32_t SOUNDDECK_APO_CAPACITY_FRAMES = 48000U;      // 1.0 sec stereo @ 48 kHz
static const uint32_t SOUNDDECK_APO_FLAG_MIC_MUTE      = 0x00000001U;
static const uint32_t SOUNDDECK_APO_FLAG_MIX_ENABLE    = 0x00000002U;
static const uint32_t SOUNDDECK_APO_FLAG_MIC_CH_SHIFT  = 2U;
static const uint32_t SOUNDDECK_APO_FLAG_MIC_CH_MASK   = 0x0000000CU; // 0=Stereo, 1=MonoSum, 2=LeftOnly, 3=RightOnly

static const wchar_t* const SOUNDDECK_APO_SHM_GLOBAL = L"Global\\SoundDeck_ApoMix_v1";
static const wchar_t* const SOUNDDECK_APO_SHM_LOCAL  = L"Local\\SoundDeck_ApoMix_v1";

#pragma pack(push, 8)
struct SoundDeckApoSharedState {
    uint32_t magic;
    uint32_t version;
    uint32_t capacityFrames;
    uint32_t sourceSampleRate;

    volatile int64_t writeFrame;
    volatile int64_t readFrame;
    volatile int64_t lastProducerTickMs;
    volatile int64_t lastApoTickMs;

    volatile uint32_t apoSampleRate;
    volatile uint32_t apoChannels;
    volatile uint32_t flags;
    volatile uint32_t activeInstances;

    volatile float soundGain;
    volatile float micGain;
    volatile float micPeak;
    volatile float outputPeak;

    volatile uint32_t childStatus;       // 0=none, 1=no_guid, 2=no_reg, 3=not_toplevel, 4=cocreate_fail, 5=qi_fail, 6=init_fail, 7=init_ok, 8=lock_fail, 9=active
    volatile int32_t  childLastHr;
    volatile uint32_t childProcessCount;
    uint8_t           reserved[52];
    float samples[SOUNDDECK_APO_CAPACITY_FRAMES * 2];
};
#pragma pack(pop)
