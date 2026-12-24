// Pictures in Explorer for Windows that cannot show them itself. Two small COM objects:
//   Thumbnail provider: the standard one of Windows goes first. What it cannot do is decoded here (WebP, libwebp)
//                       or by "Safelight.exe --thumbnail" (everything else). Videos: a frame from Media Foundation,
//                       and without a decoder in Windows (HEVC and VP9 on LTSC) from the player of Safelight.
//                       Windows loads it into its isolated thumbnail process, never into Explorer itself.
//   Icon handler:       the table and list views of Explorer have no thumbnails, only icons, so the icon of a picture
//                       becomes its small copy. This one runs inside Explorer and therefore decodes nothing:
//                       it asks Windows for the thumbnail, which is made in the isolated process and cached.
// Safelight registers both for the current user, only when the switch in Settings is on, and only in its own entries:
// they work for the files that open in Safelight by default, and nothing of Windows or of other programs is replaced.
#define COBJMACROS
#define INITGUID
#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <thumbcache.h>
#include <propsys.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <stdio.h>
#include <stdlib.h>
#include "webp/decode.h"
#include "webp/demux.h"

// The same ids are in Core/Thumbnails.cs
static const CLSID ClsidThumb = { 0x6b0f2c1e, 0x93d4, 0x4c57, { 0xa8, 0x1d, 0x5e, 0x27, 0xc4, 0x90, 0x3b, 0xf6 } };
static const CLSID ClsidIcon = { 0x2d7a95b3, 0x41fe, 0x4e08, { 0x9c, 0x62, 0xb1, 0x0a, 0x7f, 0x58, 0xd3, 0x24 } };
static const ULONGLONG MaxFile = 1024ull << 20;
static LONG g_live;
static HINSTANCE g_dll;

BOOL WINAPI DllMain(HINSTANCE dll, DWORD reason, void *reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) { g_dll = dll; DisableThreadLibraryCalls(dll); }
    return TRUE;
}

// ---- thumbnail provider ----

typedef struct {
    IThumbnailProvider thumb;
    IInitializeWithStream init;
    LONG refs;
    IStream *stream;
} Provider;

static Provider *FromInit(IInitializeWithStream *p) { return CONTAINING_RECORD(p, Provider, init); }

static HRESULT STDMETHODCALLTYPE QueryInterface(IThumbnailProvider *self, REFIID id, void **out)
{
    Provider *p = (Provider *)self;
    if (!out) return E_POINTER;
    if (IsEqualIID(id, &IID_IUnknown) || IsEqualIID(id, &IID_IThumbnailProvider)) *out = &p->thumb;
    else if (IsEqualIID(id, &IID_IInitializeWithStream)) *out = &p->init;
    else { *out = NULL; return E_NOINTERFACE; }
    InterlockedIncrement(&p->refs);
    return S_OK;
}
static ULONG STDMETHODCALLTYPE AddRef(IThumbnailProvider *self) { return InterlockedIncrement(&((Provider *)self)->refs); }
static ULONG STDMETHODCALLTYPE Release(IThumbnailProvider *self)
{
    Provider *p = (Provider *)self;
    LONG n = InterlockedDecrement(&p->refs);
    if (n == 0) {
        if (p->stream) IStream_Release(p->stream);
        free(p);
        InterlockedDecrement(&g_live);
    }
    return n;
}

// Size and extension of the file: some formats have no signature to tell them by
static HRESULT Describe(IStream *s, ULONGLONG *size, WCHAR ext[16])
{
    STATSTG st = { 0 };
    ext[0] = 0;
    HRESULT hr = IStream_Stat(s, &st, STATFLAG_DEFAULT);
    if (FAILED(hr)) hr = IStream_Stat(s, &st, STATFLAG_NONAME);
    if (FAILED(hr)) return hr;
    if (st.pwcsName) {
        const WCHAR *dot = wcsrchr(st.pwcsName, L'.');
        if (dot && wcslen(dot) < 16 && !wcspbrk(dot, L"\\/:\" ")) wcscpy(ext, dot);
        CoTaskMemFree(st.pwcsName);
    }
    *size = st.cbSize.QuadPart;
    return S_OK;
}

static HRESULT ReadAll(IStream *s, size_t total, uint8_t **data)
{
    HRESULT hr = S_OK;
    size_t got = 0;
    uint8_t *buf = malloc(total);
    if (!buf) return E_OUTOFMEMORY;
    while (got < total) {
        ULONG n = 0;
        hr = IStream_Read(s, buf + got, (ULONG)(total - got), &n);
        if (FAILED(hr) || n == 0) break;
        got += n;
    }
    if (got < total) { free(buf); return FAILED(hr) ? hr : E_FAIL; }
    *data = buf;
    return S_OK;
}

// Decodes straight into a bitmap that fits into cx by cx. Small pictures are not enlarged.
static HRESULT DecodeWebp(const uint8_t *data, size_t size, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    WebPDecoderConfig c;
    if (!WebPInitDecoderConfig(&c)) return E_FAIL;
    if (WebPGetFeatures(data, size, &c.input) != VP8_STATUS_OK) return E_FAIL;
    int w = c.input.width, h = c.input.height, big = w > h ? w : h;
    if (w <= 0 || h <= 0) return E_FAIL;
    if (big > (int)cx) {
        w = MulDiv(w, cx, big); h = MulDiv(h, cx, big);
        if (w < 1) w = 1;
        if (h < 1) h = 1;
        c.options.use_scaling = 1; c.options.scaled_width = w; c.options.scaled_height = h;
    }
    BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), w, -h, 1, 32, BI_RGB } };
    void *bits = NULL;
    HBITMAP b = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
    if (!b) return E_OUTOFMEMORY;
    c.output.colorspace = MODE_BGRA;   // straight alpha, the same as the Windows handler gives for PNG
    c.output.is_external_memory = 1;
    c.output.u.RGBA.rgba = bits;
    c.output.u.RGBA.stride = w * 4;
    c.output.u.RGBA.size = (size_t)w * h * 4;
    VP8StatusCode r = WebPDecode(data, size, &c);
    WebPFreeDecBuffer(&c.output);
    if (r != VP8_STATUS_OK) { DeleteObject(b); return E_FAIL; }
    *bmp = b;
    *alpha = c.input.has_alpha ? WTSAT_ARGB : WTSAT_RGB;
    return S_OK;
}

// How the camera was held, 1 to 8 as in EXIF
static int Orientation(const uint8_t *e, size_t size)
{
    if (size > 6 && !memcmp(e, "Exif\0\0", 6)) { e += 6; size -= 6; }
    if (size < 14) return 1;
    BOOL little = e[0] == 'I';
#define SHORT_AT(p) (little ? e[p] | e[(p) + 1] << 8 : e[p] << 8 | e[(p) + 1])
    size_t dir = little ? (size_t)SHORT_AT(6) << 16 | SHORT_AT(4) : (size_t)SHORT_AT(4) << 16 | SHORT_AT(6);
    if (dir + 2 > size) return 1;
    for (size_t at = dir + 2, n = SHORT_AT(dir); n && at + 12 <= size; n--, at += 12)
        if (SHORT_AT(at) == 274) return SHORT_AT(at + 8);
#undef SHORT_AT
    return 1;
}

// Replaces the picture with an upright one
static void Turn(HBITMAP *bmp, int turn)
{
    BITMAP from;
    if (turn < 2 || turn > 8 || !GetObjectW(*bmp, sizeof from, &from) || !from.bmBits) return;
    int w = from.bmWidth, h = from.bmHeight, nw = turn > 4 ? h : w, nh = turn > 4 ? w : h;
    BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), nw, -nh, 1, 32, BI_RGB } };
    void *bits = NULL;
    HBITMAP b = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
    if (!b) return;
    for (int y = 0; y < nh; y++)
        for (int x = 0; x < nw; x++) {
            int sx = turn > 4 ? y : x, sy = turn > 4 ? x : y;
            if (turn == 2 || turn == 3 || turn == 7 || turn == 8) sx = w - 1 - sx;
            if (turn == 3 || turn == 4 || turn == 6 || turn == 7) sy = h - 1 - sy;
            ((DWORD *)bits)[y * nw + x] = ((const DWORD *)from.bmBits)[sy * w + sx];
        }
    DeleteObject(*bmp);
    *bmp = b;
}

static BOOL WriteAll(const WCHAR *path, const uint8_t *data, size_t size)
{
    HANDLE f = CreateFileW(path, GENERIC_WRITE, 0, NULL, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY, NULL);
    if (f == INVALID_HANDLE_VALUE) return FALSE;
    DWORD n = 0;
    BOOL ok = WriteFile(f, data, (DWORD)size, &n, NULL) && n == size;
    CloseHandle(f);
    return ok;
}

// The result is written by Program.Thumbnail: width, height, then BGRA rows with straight alpha
static HRESULT LoadResult(const WCHAR *path, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) return E_FAIL;
    int wh[2]; DWORD n = 0; HRESULT hr = E_FAIL;
    if (ReadFile(f, wh, sizeof wh, &n, NULL) && n == sizeof wh && wh[0] > 0 && wh[1] > 0 && wh[0] <= (int)cx && wh[1] <= (int)cx) {
        BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), wh[0], -wh[1], 1, 32, BI_RGB } };
        void *bits = NULL; DWORD want = (DWORD)wh[0] * wh[1] * 4;
        HBITMAP b = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
        if (b && ReadFile(f, bits, want, &n, NULL) && n == want) { *bmp = b; *alpha = WTSAT_ARGB; hr = S_OK; }
        else if (b) DeleteObject(b);
    }
    CloseHandle(f);
    return hr;
}

static HRESULT DecodeInApp(const uint8_t *data, size_t size, const WCHAR *ext, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    WCHAR app[MAX_PATH], base[MAX_PATH + 64], in[MAX_PATH + 96], out[MAX_PATH + 96], cmd[4 * MAX_PATH + 300];
    DWORD len = GetModuleFileNameW(g_dll, app, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) return E_FAIL;
    *wcsrchr(app, L'\\') = 0;
    GUID id;
    WCHAR name[40];
    if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(&id, name, 40)) return E_FAIL;
    // Data\temp of the app; when the folder is read-only, the temporary folder of the user
    _snwprintf(base, MAX_PATH + 64, L"%ls\\Data", app); CreateDirectoryW(base, NULL);
    _snwprintf(base, MAX_PATH + 64, L"%ls\\Data\\temp", app); CreateDirectoryW(base, NULL);
    _snwprintf(in, MAX_PATH + 96, L"%ls\\%ls%ls", base, name, ext);
    if (!WriteAll(in, data, size)) {
        DeleteFileW(in);
        len = GetTempPathW(MAX_PATH, base);
        if (len == 0 || len >= MAX_PATH) return E_FAIL;
        base[len - 1] = 0;
        _snwprintf(in, MAX_PATH + 96, L"%ls\\%ls%ls", base, name, ext);
        if (!WriteAll(in, data, size)) { DeleteFileW(in); return E_FAIL; }
    }
    _snwprintf(out, MAX_PATH + 96, L"%ls\\%ls.bgra", base, name);
    _snwprintf(cmd, 4 * MAX_PATH + 300, L"\"%ls\\Safelight.exe\" --thumbnail \"%ls\" \"%ls\" %u", app, in, out, cx);
    STARTUPINFOW si = { sizeof si };
    PROCESS_INFORMATION pi;
    HRESULT hr = E_FAIL;
    if (CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS, NULL, app, &si, &pi)) {
        DWORD code = 1;
        if (WaitForSingleObject(pi.hProcess, 30000) != WAIT_OBJECT_0) { TerminateProcess(pi.hProcess, 1); WaitForSingleObject(pi.hProcess, 2000); }
        else GetExitCodeProcess(pi.hProcess, &code);
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        if (code == 0) hr = LoadResult(out, cx, bmp, alpha);
    }
    DeleteFileW(in); DeleteFileW(out);
    return hr;
}

// ---- videos ----

// "Open with… → Always" gives Safelight one type for all its files, so this handler gets videos too.
// The standard video handler of Windows cannot be called from here: it takes a file, and we are given a stream.
static BOOL IsVideo(const WCHAR *ext)
{
    // The same list is in Core/Formats.cs
    static const WCHAR *const list[] = { L".mp4", L".m4v", L".mov", L".mkv", L".webm", L".avi", L".wmv", L".flv", L".f4v", L".mpg", L".mpeg", L".m2v",
        L".m2ts", L".mts", L".ts", L".3gp", L".3g2", L".ogv", L".vob", L".mxf", L".asf", L".divx", L".ivf", L".obu", L".y4m", L".rmvb" };
    for (size_t i = 0; i < sizeof list / sizeof *list; i++) if (!_wcsicmp(ext, list[i])) return TRUE;
    return FALSE;
}

// Loaded on demand, so that Explorer does not get Media Foundation along with the icon handler
static HRESULT (WINAPI *MFStartupDyn)(ULONG, DWORD);
static HRESULT (WINAPI *MFShutdownDyn)(void);
static HRESULT (WINAPI *MFCreateMediaTypeDyn)(IMFMediaType **);
static HRESULT (WINAPI *MFCreateAttributesDyn)(IMFAttributes **, UINT32);
static HRESULT (WINAPI *MFCreateMFByteStreamOnStreamDyn)(IStream *, IMFByteStream **);
static HRESULT (WINAPI *MFCreateSourceReaderFromByteStreamDyn)(IMFByteStream *, IMFAttributes *, IMFSourceReader **);

static BOOL LoadMediaFoundation(void)
{
    HMODULE p = LoadLibraryExW(L"mfplat.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32), r = LoadLibraryExW(L"mfreadwrite.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!p || !r) return FALSE;   // editions "N" of Windows come without it
    *(FARPROC *)&MFStartupDyn = GetProcAddress(p, "MFStartup");
    *(FARPROC *)&MFShutdownDyn = GetProcAddress(p, "MFShutdown");
    *(FARPROC *)&MFCreateMediaTypeDyn = GetProcAddress(p, "MFCreateMediaType");
    *(FARPROC *)&MFCreateAttributesDyn = GetProcAddress(p, "MFCreateAttributes");
    *(FARPROC *)&MFCreateMFByteStreamOnStreamDyn = GetProcAddress(p, "MFCreateMFByteStreamOnStream");
    *(FARPROC *)&MFCreateSourceReaderFromByteStreamDyn = GetProcAddress(r, "MFCreateSourceReaderFromByteStream");
    return MFStartupDyn && MFShutdownDyn && MFCreateMediaTypeDyn && MFCreateAttributesDyn && MFCreateMFByteStreamOnStreamDyn && MFCreateSourceReaderFromByteStreamDyn;
}

static const CLSID ClsidTable = { 0x00000323, 0, 0, { 0xc0, 0, 0, 0, 0, 0, 0, 0x46 } };   // global interface table of COM
static const GUID TimeIn100ns = { 0 };

typedef struct {
    IGlobalInterfaceTable *table;
    DWORD cookie;
    const WCHAR *ext;
    UINT cx;
    HBITMAP bmp;
    HRESULT hr;
} VideoJob;

// src: top-down BGRX rows. Turned clockwise by angle and averaged down to fit into cx by cx
static HBITMAP FitFrame(const BYTE *src, LONG stride, int w, int h, double aspect, int angle, UINT cx)
{
    BOOL side = angle == 90 || angle == 270;
    double fw = (side ? h : w * aspect), fh = (side ? w * aspect : h), k = (double)cx / (fw > fh ? fw : fh);
    if (k > 1) k = 1;
    int dw = (int)(fw * k + 0.5), dh = (int)(fh * k + 0.5);
    if (dw < 1) dw = 1;
    if (dh < 1) dh = 1;
    if (dw > (int)cx) dw = cx;
    if (dh > (int)cx) dh = cx;
    BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), dw, -dh, 1, 32, BI_RGB } };
    BYTE *dst = NULL;
    HBITMAP bmp = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, (void **)&dst, NULL, 0);
    if (!bmp) return NULL;
    int tw = side ? dh : dw, th = side ? dw : dh;   // size of the result before turning
    for (int y = 0; y < th; y++) for (int x = 0; x < tw; x++) {
        int sx = (int)((LONGLONG)x * w / tw), ex = (int)((LONGLONG)(x + 1) * w / tw), sy = (int)((LONGLONG)y * h / th), ey = (int)((LONGLONG)(y + 1) * h / th);
        if (ex <= sx) ex = sx + 1;
        if (ey <= sy) ey = sy + 1;
        unsigned b = 0, g = 0, r = 0, n = (unsigned)(ex - sx) * (ey - sy);
        for (int j = sy; j < ey; j++) for (int i = sx; i < ex; i++) { const BYTE *s = src + (ptrdiff_t)j * stride + i * 4; b += s[0]; g += s[1]; r += s[2]; }
        int ox = angle == 90 ? th - 1 - y : angle == 180 ? tw - 1 - x : angle == 270 ? y : x;
        int oy = angle == 90 ? x : angle == 180 ? th - 1 - y : angle == 270 ? tw - 1 - x : y;
        BYTE *d = dst + ((size_t)oy * dw + ox) * 4;
        d[0] = (BYTE)(b / n); d[1] = (BYTE)(g / n); d[2] = (BYTE)(r / n); d[3] = 255;
    }
    return bmp;
}

static HRESULT GrabFrame(IMFSourceReader *reader, UINT cx, LONGLONG target, HBITMAP *bmp)
{
    const DWORD video = MF_SOURCE_READER_FIRST_VIDEO_STREAM;
    IMFMediaType *type = NULL;
    IMFSample *sample = NULL;
    IMFMediaBuffer *buffer = NULL;
    HRESULT hr = S_OK;
    if (target > 0) {
        PROPVARIANT pos;
        PropVariantInit(&pos);
        pos.vt = VT_I8; pos.hVal.QuadPart = target;
        IMFSourceReader_SetCurrentPosition(reader, &TimeIn100ns, &pos);
    }
    // Seeking lands on the key frame before that moment: go on to the moment itself, but for no longer than a second
    ULONGLONG until = GetTickCount64() + 1000;
    for (;;) {
        DWORD flags = 0;
        LONGLONG time = 0;
        IMFSample *next = NULL;
        hr = IMFSourceReader_ReadSample(reader, video, 0, NULL, &flags, &time, &next);
        if (SUCCEEDED(hr) && next) {
            if (sample) IMFSample_Release(sample);
            sample = next;
        }
        if (FAILED(hr) || (flags & (MF_SOURCE_READERF_ENDOFSTREAM | MF_SOURCE_READERF_ERROR))) break;
        if (sample ? time >= target || GetTickCount64() > until : GetTickCount64() > until + 9000) break;
    }
    if (!sample) return FAILED(hr) ? hr : E_FAIL;

    UINT64 size = 0, par = 0;
    UINT32 angle = 0, stride = 0;
    int x = 0, y = 0, w = 0, h = 0;
    double aspect = 1;
    hr = IMFSourceReader_GetCurrentMediaType(reader, video, &type);
    if (SUCCEEDED(hr)) hr = IMFMediaType_GetUINT64(type, &MF_MT_FRAME_SIZE, &size);
    if (SUCCEEDED(hr)) {
        int fw = (int)(size >> 32), fh = (int)(UINT32)size;
        w = fw; h = fh;
        // Decoders work in blocks of 16 lines: 1080 comes as 1088 with the visible part given separately
        MFVideoArea area; UINT32 n = 0;
        if (SUCCEEDED(IMFMediaType_GetBlob(type, &MF_MT_MINIMUM_DISPLAY_APERTURE, (UINT8 *)&area, sizeof area, &n)) && n == sizeof area
            && area.OffsetX.value >= 0 && area.OffsetY.value >= 0 && area.Area.cx > 0 && area.Area.cy > 0
            && area.OffsetX.value + area.Area.cx <= fw && area.OffsetY.value + area.Area.cy <= fh) {
            x = area.OffsetX.value; y = area.OffsetY.value; w = area.Area.cx; h = area.Area.cy;
        }
        if (SUCCEEDED(IMFMediaType_GetUINT64(type, &MF_MT_PIXEL_ASPECT_RATIO, &par)) && (UINT32)par && par >> 32) aspect = (double)(par >> 32) / (UINT32)par;
        if (aspect < 0.1 || aspect > 10) aspect = 1;
        if (FAILED(IMFMediaType_GetUINT32(type, &MF_MT_VIDEO_ROTATION, &angle))) angle = 0;
        LONG pitch = SUCCEEDED(IMFMediaType_GetUINT32(type, &MF_MT_DEFAULT_STRIDE, &stride)) && stride ? (LONG)stride : fw * 4;
        BYTE *data = NULL; DWORD len = 0;
        hr = IMFSample_ConvertToContiguousBuffer(sample, &buffer);
        if (SUCCEEDED(hr)) hr = IMFMediaBuffer_Lock(buffer, &data, NULL, &len);
        if (SUCCEEDED(hr)) {
            size_t row = pitch < 0 ? (size_t)-(LONGLONG)pitch : (size_t)pitch;
            if (w <= 0 || h <= 0 || row < (size_t)fw * 4 || len < row * fh) hr = E_FAIL;
            else {
                const BYTE *top = pitch < 0 ? data + row * (fh - 1) : data;
                *bmp = FitFrame(top + (ptrdiff_t)y * pitch + x * 4, pitch, w, h, aspect, angle % 360, cx);
                if (!*bmp) hr = E_OUTOFMEMORY;
            }
            IMFMediaBuffer_Unlock(buffer);
        }
    }
    if (buffer) IMFMediaBuffer_Release(buffer);
    if (type) IMFMediaType_Release(type);
    IMFSample_Release(sample);
    return hr;
}

static double Brightness(HBITMAP bmp)
{
    DIBSECTION d;
    if (GetObjectW(bmp, sizeof d, &d) != sizeof d || !d.dsBm.bmBits) return 0;
    size_t n = (size_t)d.dsBm.bmWidth * d.dsBm.bmHeight;
    const BYTE *p = d.dsBm.bmBits;
    ULONGLONG sum = 0;
    for (size_t i = 0; i < n; i++, p += 4) sum += p[0] + p[1] * 6 + p[2] * 3;
    return sum / 10.0 / n;
}

// The very first frame is often black, so not that one. A dark scene says nothing at the size of an icon: then look further on
static HRESULT PickFrame(IMFSourceReader *reader, UINT cx, HBITMAP *bmp)
{
    const DWORD video = MF_SOURCE_READER_FIRST_VIDEO_STREAM;
    IMFMediaType *type = NULL;
    HRESULT hr = IMFSourceReader_SetStreamSelection(reader, MF_SOURCE_READER_ALL_STREAMS, FALSE);
    if (SUCCEEDED(hr)) hr = IMFSourceReader_SetStreamSelection(reader, video, TRUE);
    if (SUCCEEDED(hr)) hr = MFCreateMediaTypeDyn(&type);
    if (SUCCEEDED(hr)) hr = IMFMediaType_SetGUID(type, &MF_MT_MAJOR_TYPE, &MFMediaType_Video);
    if (SUCCEEDED(hr)) hr = IMFMediaType_SetGUID(type, &MF_MT_SUBTYPE, &MFVideoFormat_RGB32);
    if (SUCCEEDED(hr)) hr = IMFSourceReader_SetCurrentMediaType(reader, video, NULL, type);
    if (type) IMFMediaType_Release(type);
    if (FAILED(hr)) return hr;

    PROPVARIANT v;
    LONGLONG length = 0;
    PropVariantInit(&v);
    if (SUCCEEDED(IMFSourceReader_GetPresentationAttribute(reader, MF_SOURCE_READER_MEDIASOURCE, &MF_PD_DURATION, &v)) && v.vt == VT_UI8) length = (LONGLONG)v.uhVal.QuadPart;
    PropVariantClear(&v);
    const LONGLONG at[] = { length / 10 > 100000000 ? 100000000 : length / 10, length * 3 / 10, length / 2, length * 7 / 10 };
    double light = -1;
    for (int i = 0; i < 4; i++) {
        HBITMAP b = NULL;
        HRESULT r = GrabFrame(reader, cx, at[i], &b);
        if (FAILED(r) || !b) { if (i == 0) hr = FAILED(r) ? r : E_FAIL; break; }
        double now = Brightness(b);
        if (now > light) { if (*bmp) DeleteObject(*bmp); *bmp = b; light = now; }
        else DeleteObject(b);
        if (light >= 40 || length <= 0) break;
    }
    return hr;
}

static DWORD WINAPI VideoThread(void *arg)
{
    VideoJob *j = arg;
    IStream *stream = NULL;
    IMFByteStream *bytes = NULL;
    IMFAttributes *attr = NULL, *name = NULL;
    IMFSourceReader *reader = NULL;
    j->hr = CoInitializeEx(NULL, COINIT_MULTITHREADED);
    if (FAILED(j->hr)) return 0;
    HRESULT hr = LoadMediaFoundation() ? MFStartupDyn(MF_VERSION, MFSTARTUP_LITE) : E_FAIL;
    if (SUCCEEDED(hr)) {
        hr = IGlobalInterfaceTable_GetInterfaceFromGlobal(j->table, j->cookie, &IID_IStream, (void **)&stream);
        if (SUCCEEDED(hr)) hr = MFCreateMFByteStreamOnStreamDyn(stream, &bytes);
        if (SUCCEEDED(hr) && SUCCEEDED(IMFByteStream_QueryInterface(bytes, &IID_IMFAttributes, (void **)&name))) {
            WCHAR file[24] = L"video";   // the extension helps to choose the parser
            wcscat(file, j->ext);
            IMFAttributes_SetString(name, &MF_BYTESTREAM_ORIGIN_NAME, file);
            IMFAttributes_Release(name);
        }
        if (SUCCEEDED(hr)) hr = MFCreateAttributesDyn(&attr, 1);
        if (SUCCEEDED(hr)) hr = IMFAttributes_SetUINT32(attr, &MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, TRUE);
        if (SUCCEEDED(hr)) hr = MFCreateSourceReaderFromByteStreamDyn(bytes, attr, &reader);
        if (SUCCEEDED(hr)) hr = PickFrame(reader, j->cx, &j->bmp);
        if (reader) IMFSourceReader_Release(reader);
        if (attr) IMFAttributes_Release(attr);
        if (bytes) IMFByteStream_Release(bytes);
        if (stream) IStream_Release(stream);
        MFShutdownDyn();
    }
    j->hr = hr;
    CoUninitialize();
    return 0;
}

// Media Foundation reads from its own threads, and the stream belongs to this one:
// the work goes to a separate thread with a pointer of its own, and calls back to this thread are served meanwhile.
static HRESULT VideoFrame(IStream *s, const WCHAR *ext, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    VideoJob j = { NULL, 0, ext, cx, NULL, E_FAIL };
    HRESULT hr = CoCreateInstance(&ClsidTable, NULL, CLSCTX_INPROC_SERVER, &IID_IGlobalInterfaceTable, (void **)&j.table);
    if (FAILED(hr)) return hr;
    hr = IGlobalInterfaceTable_RegisterInterfaceInGlobal(j.table, (IUnknown *)s, &IID_IStream, &j.cookie);
    if (SUCCEEDED(hr)) {
        HANDLE t = CreateThread(NULL, 0, VideoThread, &j, 0, NULL);
        if (t) {
            DWORD i;
            while (WaitForSingleObject(t, 0) != WAIT_OBJECT_0)
                if (FAILED(CoWaitForMultipleHandles(0, INFINITE, 1, &t, &i))) WaitForSingleObject(t, 50);
            CloseHandle(t);
            hr = j.hr;
        }
        else hr = E_FAIL;
        IGlobalInterfaceTable_RevokeInterfaceFromGlobal(j.table, j.cookie);
    }
    IGlobalInterfaceTable_Release(j.table);
    if (SUCCEEDED(hr) && !j.bmp) hr = E_FAIL;
    if (SUCCEEDED(hr)) { *bmp = j.bmp; *alpha = WTSAT_RGB; }
    return hr;
}

static BOOL PipeRead(HANDLE h, void *to, DWORD size)
{
    for (DWORD n, got = 0; got < size; got += n) if (!ReadFile(h, (BYTE *)to + got, size - got, &n, NULL) || n == 0) return FALSE;
    return TRUE;
}
static BOOL PipeWrite(HANDLE h, const void *from, DWORD size)
{
    for (DWORD n, put = 0; put < size; put += n) if (!WriteFile(h, (const BYTE *)from + put, size - put, &n, NULL)) return FALSE;
    return TRUE;
}

// Answers the requests of Program.VideoThumbnail until the picture comes. The app closes itself after 20 seconds, that ends it too.
static HRESULT Serve(IStream *s, HANDLE from, HANDLE to, UINT cx, HBITMAP *bmp)
{
    enum { Most = 1 << 20 };
    BYTE *buf = malloc(Most + 4);
    if (!buf) return E_OUTOFMEMORY;
    HRESULT hr = E_FAIL;
    struct { LONGLONG offset; int count; } ask;
    while (PipeRead(from, &ask.offset, 8) && PipeRead(from, &ask.count, 4)) {
        if (ask.offset < 0) {
            int wh[2];
            if (!PipeRead(from, wh, sizeof wh) || wh[0] <= 0 || wh[1] <= 0 || wh[0] > (int)cx || wh[1] > (int)cx) break;
            BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), wh[0], -wh[1], 1, 32, BI_RGB } };
            void *bits = NULL;
            HBITMAP b = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, &bits, NULL, 0);
            if (b && PipeRead(from, bits, (DWORD)wh[0] * wh[1] * 4)) { *bmp = b; hr = S_OK; }
            else if (b) DeleteObject(b);
            break;
        }
        LARGE_INTEGER at;
        at.QuadPart = ask.offset;
        ULONG want = ask.count < 0 ? 0 : ask.count > Most ? Most : ask.count, got = 0;
        if (FAILED(IStream_Seek(s, at, STREAM_SEEK_SET, NULL)) || FAILED(IStream_Read(s, buf + 4, want, &got))) break;
        *(int *)buf = (int)got;
        if (!PipeWrite(to, buf, got + 4)) break;
    }
    free(buf);
    return hr;
}

static HRESULT VideoFrameInApp(IStream *s, ULONGLONG size, const WCHAR *ext, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    WCHAR app[MAX_PATH], cmd[MAX_PATH + 120];
    DWORD len = GetModuleFileNameW(g_dll, app, MAX_PATH);
    if (len == 0 || len >= MAX_PATH) return E_FAIL;
    *wcsrchr(app, L'\\') = 0;
    _snwprintf(cmd, MAX_PATH + 120, L"\"%ls\\Safelight.exe\" --video-thumbnail %ls %llu %u", app, ext, size, cx);
    SECURITY_ATTRIBUTES sa = { sizeof sa, NULL, TRUE };
    HANDLE theirIn = NULL, ourOut = NULL, ourIn = NULL, theirOut = NULL;
    HRESULT hr = E_FAIL;
    SIZE_T n = 0;
    InitializeProcThreadAttributeList(NULL, 1, 0, &n);
    LPPROC_THREAD_ATTRIBUTE_LIST list = malloc(n);
    if (list && !InitializeProcThreadAttributeList(list, 1, 0, &n)) { free(list); list = NULL; }
    if (list && CreatePipe(&theirIn, &ourOut, &sa, 1 << 20) && CreatePipe(&ourIn, &theirOut, &sa, 1 << 16)) {
        SetHandleInformation(ourOut, HANDLE_FLAG_INHERIT, 0);
        SetHandleInformation(ourIn, HANDLE_FLAG_INHERIT, 0);
        // Only these two handles go to the app, not everything that the process around us has open
        HANDLE give[2] = { theirIn, theirOut };
        STARTUPINFOEXW si = { { sizeof si } };
        PROCESS_INFORMATION pi;
        si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
        si.StartupInfo.hStdInput = theirIn; si.StartupInfo.hStdOutput = theirOut;
        si.lpAttributeList = list;
        if (UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, give, sizeof give, NULL, NULL)
            && CreateProcessW(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW | BELOW_NORMAL_PRIORITY_CLASS | EXTENDED_STARTUPINFO_PRESENT, NULL, app, &si.StartupInfo, &pi)) {
            CloseHandle(theirIn); CloseHandle(theirOut);
            theirIn = theirOut = NULL;
            hr = Serve(s, ourIn, ourOut, cx, bmp);
            CloseHandle(ourOut);
            ourOut = NULL;
            if (WaitForSingleObject(pi.hProcess, 3000) != WAIT_OBJECT_0) TerminateProcess(pi.hProcess, 1);
            CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        }
    }
    if (theirIn) CloseHandle(theirIn);
    if (theirOut) CloseHandle(theirOut);
    if (ourIn) CloseHandle(ourIn);
    if (ourOut) CloseHandle(ourOut);
    if (list) { DeleteProcThreadAttributeList(list); free(list); }
    if (SUCCEEDED(hr)) *alpha = WTSAT_RGB;
    return hr;
}

// The handler that Windows uses for pictures
static const CLSID ClsidPhoto = { 0xc7657c4a, 0x9f68, 0x40fa, { 0xa4, 0xdf, 0x96, 0xbc, 0x08, 0xeb, 0x35, 0x51 } };

static HRESULT Standard(IStream *s, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    IThumbnailProvider *t = NULL;
    IInitializeWithStream *i = NULL;
    HRESULT hr = CoCreateInstance(&ClsidPhoto, NULL, CLSCTX_INPROC_SERVER, &IID_IThumbnailProvider, (void **)&t);
    if (SUCCEEDED(hr)) hr = IThumbnailProvider_QueryInterface(t, &IID_IInitializeWithStream, (void **)&i);
    if (SUCCEEDED(hr)) hr = IInitializeWithStream_Initialize(i, s, STGM_READ);
    if (SUCCEEDED(hr)) hr = IThumbnailProvider_GetThumbnail(t, cx, bmp, alpha);
    if (SUCCEEDED(hr) && !*bmp) hr = E_FAIL;
    if (i) IInitializeWithStream_Release(i);
    if (t) IThumbnailProvider_Release(t);
    return hr;
}

static HRESULT STDMETHODCALLTYPE GetThumbnail(IThumbnailProvider *self, UINT cx, HBITMAP *bmp, WTS_ALPHATYPE *alpha)
{
    Provider *p = (Provider *)self;
    if (!bmp || !alpha) return E_POINTER;
    *bmp = NULL; *alpha = WTSAT_UNKNOWN;
    if (!p->stream) return E_UNEXPECTED;
    if (cx == 0 || cx > 16384) return E_INVALIDARG;
    if (SUCCEEDED(Standard(p->stream, cx, bmp, alpha))) return S_OK;
    *bmp = NULL; *alpha = WTSAT_UNKNOWN;
    LARGE_INTEGER start = { 0 };
    uint8_t *data; ULONGLONG total = 0; WCHAR ext[16];
    HRESULT hr = IStream_Seek(p->stream, start, STREAM_SEEK_SET, NULL);
    if (SUCCEEDED(hr)) hr = Describe(p->stream, &total, ext);
    if (FAILED(hr)) return hr;
    if (IsVideo(ext)) {
        hr = VideoFrame(p->stream, ext, cx, bmp, alpha);
        return SUCCEEDED(hr) ? hr : VideoFrameInApp(p->stream, total, ext, cx, bmp, alpha);
    }
    if (total == 0 || total > MaxFile) return E_FAIL;
    size_t size = (size_t)total;
    hr = ReadAll(p->stream, size, &data);
    if (FAILED(hr)) return hr;
    if (size > 12 && !memcmp(data, "RIFF", 4) && !memcmp(data + 8, "WEBP", 4)) {
        // An animation is a container: its first frame is a complete picture of its own
        WebPData whole = { data, size };
        WebPDemuxer *d = WebPDemux(&whole);
        WebPIterator it;
        if (d && WebPDemuxGetFrame(d, 1, &it)) {
            hr = WebPDemuxGetI(d, WEBP_FF_FRAME_COUNT) > 1
                ? DecodeWebp(it.fragment.bytes, it.fragment.size, cx, bmp, alpha)
                : DecodeWebp(data, size, cx, bmp, alpha);
            WebPDemuxReleaseIterator(&it);
        }
        else hr = DecodeWebp(data, size, cx, bmp, alpha);
        WebPChunkIterator exif;
        if (SUCCEEDED(hr) && d && WebPDemuxGetChunk(d, "EXIF", 1, &exif)) {
            Turn(bmp, Orientation(exif.chunk.bytes, exif.chunk.size));
            WebPDemuxReleaseChunkIterator(&exif);
        }
        WebPDemuxDelete(d);
    }
    else hr = DecodeInApp(data, size, ext, cx, bmp, alpha);
    free(data);
    return hr;
}

static HRESULT STDMETHODCALLTYPE InitQuery(IInitializeWithStream *self, REFIID id, void **out) { return QueryInterface(&FromInit(self)->thumb, id, out); }
static ULONG STDMETHODCALLTYPE InitAddRef(IInitializeWithStream *self) { return AddRef(&FromInit(self)->thumb); }
static ULONG STDMETHODCALLTYPE InitRelease(IInitializeWithStream *self) { return Release(&FromInit(self)->thumb); }
static HRESULT STDMETHODCALLTYPE Initialize(IInitializeWithStream *self, IStream *s, DWORD mode)
{
    Provider *p = FromInit(self);
    (void)mode;
    if (!s) return E_POINTER;
    if (p->stream) return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
    IStream_AddRef(s);
    p->stream = s;
    return S_OK;
}

static IThumbnailProviderVtbl ThumbVtbl = { QueryInterface, AddRef, Release, GetThumbnail };
static IInitializeWithStreamVtbl InitVtbl = { InitQuery, InitAddRef, InitRelease, Initialize };

static HRESULT NewProvider(REFIID id, void **out)
{
    Provider *p = calloc(1, sizeof *p);
    if (!p) return E_OUTOFMEMORY;
    p->thumb.lpVtbl = &ThumbVtbl; p->init.lpVtbl = &InitVtbl; p->refs = 1;
    InterlockedIncrement(&g_live);
    HRESULT hr = QueryInterface(&p->thumb, id, out);
    Release(&p->thumb);
    return hr;
}

// ---- icon handler ----

// Declared here because the C declaration in the headers lacks the methods of IUnknown
static const IID IidExtractIcon = { 0x000214fa, 0, 0, { 0xc0, 0, 0, 0, 0, 0, 0, 0x46 } };
typedef struct PictureIcon PictureIcon;
typedef struct {
    HRESULT (STDMETHODCALLTYPE *QueryInterface)(PictureIcon *, REFIID, void **);
    ULONG (STDMETHODCALLTYPE *AddRef)(PictureIcon *);
    ULONG (STDMETHODCALLTYPE *Release)(PictureIcon *);
    HRESULT (STDMETHODCALLTYPE *GetIconLocation)(PictureIcon *, UINT, PWSTR, UINT, int *, UINT *);
    HRESULT (STDMETHODCALLTYPE *Extract)(PictureIcon *, PCWSTR, UINT, HICON *, HICON *, UINT);
} PictureIconVtbl;
struct PictureIcon { PictureIconVtbl *lpVtbl; };

typedef struct {
    PictureIcon icon;
    IPersistFile file;
    LONG refs;
    WCHAR *path;
    BYTE *px;       // the thumbnail, straight BGRA
    int w, h, want;
} Icon;

static Icon *FromFile(IPersistFile *p) { return CONTAINING_RECORD(p, Icon, file); }

static HRESULT STDMETHODCALLTYPE IconQuery(PictureIcon *self, REFIID id, void **out)
{
    Icon *p = (Icon *)self;
    if (!out) return E_POINTER;
    if (IsEqualIID(id, &IID_IUnknown) || IsEqualIID(id, &IidExtractIcon)) *out = &p->icon;
    else if (IsEqualIID(id, &IID_IPersistFile) || IsEqualIID(id, &IID_IPersist)) *out = &p->file;
    else { *out = NULL; return E_NOINTERFACE; }
    InterlockedIncrement(&p->refs);
    return S_OK;
}
static ULONG STDMETHODCALLTYPE IconAddRef(PictureIcon *self) { return InterlockedIncrement(&((Icon *)self)->refs); }
static ULONG STDMETHODCALLTYPE IconRelease(PictureIcon *self)
{
    Icon *p = (Icon *)self;
    LONG n = InterlockedDecrement(&p->refs);
    if (n == 0) { free(p->px); free(p->path); free(p); InterlockedDecrement(&g_live); }
    return n;
}

// Safelight.exe next to this DLL: its icon is used when there is no picture to show
static BOOL AppIcon(WCHAR *path, UINT cch)
{
    DWORD n = GetModuleFileNameW(g_dll, path, cch);
    WCHAR *name = n && n < cch ? wcsrchr(path, L'\\') : NULL;
    if (!name || (UINT)(name - path) + 15 > cch) return FALSE;
    wcscpy(name + 1, L"Safelight.exe");
    return TRUE;
}

static BYTE *Thumbnail(const WCHAR *path, int want, int *w, int *h);

static HRESULT STDMETHODCALLTYPE GetIconLocation(PictureIcon *self, UINT flags, PWSTR name, UINT cch, int *index, UINT *out)
{
    Icon *p = (Icon *)self;
    if (!name || !index || !out || cch < 40) return E_INVALIDARG;
    WIN32_FILE_ATTRIBUTE_DATA a;
    // Files that are only in the cloud are not downloaded for the sake of an icon
    if (!p->path || !GetFileAttributesExW(p->path, GetFileExInfoStandard, &a)
        || (a.dwFileAttributes & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS))) {
        if (!AppIcon(name, cch)) return E_FAIL;
        *index = 0; *out = 0;
        return S_OK;
    }
    if (flags & GIL_ASYNC) return E_PENDING;   // Explorer asks again from a background thread
    // The thumbnail is taken here and not in Extract: Explorer remembers what Extract gives for this name,
    // and a failure would stay with the file even after the thumbnail becomes possible
    if (!p->px) p->px = Thumbnail(p->path, p->want = 96, &p->w, &p->h);
    if (!p->px) {
        if (!AppIcon(name, cch)) return E_FAIL;
        *index = 0; *out = 0;
        return S_OK;
    }
    // The name is the key in the icon cache of Explorer: another file, or the same file after editing, gets another icon
    ULONGLONG h = 14695981039346656037ull;
    for (const WCHAR *c = p->path; *c; c++) h = (h ^ *c) * 1099511628211ull;
    h = (h ^ a.ftLastWriteTime.dwLowDateTime) * 1099511628211ull;
    h = (h ^ a.ftLastWriteTime.dwHighDateTime) * 1099511628211ull;
    h = (h ^ a.nFileSizeLow) * 1099511628211ull;
    _snwprintf(name, cch, L"safelight3:%016llx", h);
    *index = 0; *out = GIL_NOTFILENAME | GIL_PERINSTANCE;
    return S_OK;
}

// The middle square of the picture, averaged down to size by size: at 16 pixels every one of them counts
static HICON MakeIcon(const BYTE *src, int w, int h, int stride, int size)
{
    int side = w < h ? w : h, x0 = (w - side) / 2, y0 = (h - side) / 2;
    BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), size, -size, 1, 32, BI_RGB } };
    BYTE *dst = NULL;
    HBITMAP color = CreateDIBSection(NULL, &bi, DIB_RGB_COLORS, (void **)&dst, NULL, 0);
    HBITMAP mask = CreateBitmap(size, size, 1, 1, NULL);
    HICON icon = NULL;
    if (color && mask) {
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) {
            int sx = x0 + x * side / size, ex = x0 + (x + 1) * side / size, sy = y0 + y * side / size, ey = y0 + (y + 1) * side / size;
            if (ex <= sx) ex = sx + 1;
            if (ey <= sy) ey = sy + 1;
            unsigned b = 0, g = 0, r = 0, a = 0, n = (unsigned)(ex - sx) * (ey - sy);
            for (int j = sy; j < ey; j++) for (int i = sx; i < ex; i++) {
                const BYTE *s = src + (size_t)j * stride + i * 4;
                b += s[0] * s[3]; g += s[1] * s[3]; r += s[2] * s[3]; a += s[3];
            }
            BYTE *d = dst + ((size_t)y * size + x) * 4;
            if (a) { d[0] = (BYTE)(b / a); d[1] = (BYTE)(g / a); d[2] = (BYTE)(r / a); d[3] = (BYTE)(a / n); }
        }
        // A dark picture would look like a black square: stretch it until its light parts are light
        int count[256] = { 0 }, seen = 0, top = 255, n = size * size;
        for (int i = 0; i < n; i++) { const BYTE *d = dst + i * 4; if (d[3] > 127) { count[(d[0] + d[1] * 6 + d[2] * 3) / 10]++; seen++; } }
        for (int over = 0; top > 0 && (over += count[top]) <= seen / 20; ) top--;
        if (seen && top < 150) {
            int gain = 256 * 170 / (top < 28 ? 28 : top);
            for (int i = 0; i < n * 4; i++) if (i % 4 != 3) { int v = dst[i] * gain >> 8; dst[i] = (BYTE)(v > 255 ? 255 : v); }
        }
        ICONINFO ii = { TRUE, 0, 0, mask, color };
        icon = CreateIconIndirect(&ii);
    }
    if (color) DeleteObject(color);
    if (mask) DeleteObject(mask);
    return icon;
}

static BYTE *Thumbnail(const WCHAR *path, int want, int *w, int *h)
{
    IShellItemImageFactory *f = NULL;
    HBITMAP bmp = NULL;
    BYTE *px = NULL;
    if (FAILED(SHCreateItemFromParsingName(path, NULL, &IID_IShellItemImageFactory, (void **)&f))) return NULL;
    SIZE size = { want, want };
    if (SUCCEEDED(IShellItemImageFactory_GetImage(f, size, SIIGBF_THUMBNAILONLY, &bmp)) && bmp) {
        BITMAP b;
        if (GetObjectW(bmp, sizeof b, &b) && b.bmWidth > 0 && b.bmHeight > 0 && b.bmWidth <= 4096 && b.bmHeight <= 4096) {
            BITMAPINFO bi = { { sizeof(BITMAPINFOHEADER), b.bmWidth, -b.bmHeight, 1, 32, BI_RGB } };
            size_t n = (size_t)b.bmWidth * b.bmHeight;
            HDC dc = CreateCompatibleDC(NULL);
            px = malloc(n * 4);
            if (px && dc && GetDIBits(dc, bmp, 0, b.bmHeight, px, &bi, DIB_RGB_COLORS)) {
                size_t i = 0;
                while (i < n && px[i * 4 + 3] == 0) i++;
                if (i == n) for (i = 0; i < n; i++) px[i * 4 + 3] = 255;   // a bitmap without alpha
                *w = b.bmWidth; *h = b.bmHeight;
            }
            else { free(px); px = NULL; }
            if (dc) DeleteDC(dc);
        }
        DeleteObject(bmp);
    }
    IShellItemImageFactory_Release(f);
    return px;
}

static HRESULT STDMETHODCALLTYPE ExtractPicture(PictureIcon *self, PCWSTR name, UINT index, HICON *large, HICON *small_, UINT sizes)
{
    Icon *p = (Icon *)self;
    (void)name; (void)index;
    int l = LOWORD(sizes), s = HIWORD(sizes);
    if (l <= 0) l = GetSystemMetrics(SM_CXICON);
    if (s <= 0) s = GetSystemMetrics(SM_CXSMICON);
    if (l > 256) l = 256;
    if (s > 256) s = 256;
    if (large) *large = NULL;
    if (small_) *small_ = NULL;
    int most = large && l > s ? l : s;
    int want = most <= 96 ? 96 : 256;
    if (p->path && (!p->px || p->want < want)) {
        int w, h;
        BYTE *px = Thumbnail(p->path, want, &w, &h);
        if (px) { free(p->px); p->px = px; p->w = w; p->h = h; p->want = want; }
    }
    if (p->px) {
        if (large) *large = MakeIcon(p->px, p->w, p->h, p->w * 4, l);
        if (small_) *small_ = MakeIcon(p->px, p->w, p->h, p->w * 4, s);
        if ((!large || *large) && (!small_ || *small_)) return S_OK;
        if (large && *large) { DestroyIcon(*large); *large = NULL; }
        if (small_ && *small_) { DestroyIcon(*small_); *small_ = NULL; }
    }
    WCHAR file[MAX_PATH];
    if (!AppIcon(file, MAX_PATH)) return E_FAIL;
    return SHDefExtractIconW(file, 0, 0, large, small_, MAKELONG(l, s));
}

static HRESULT STDMETHODCALLTYPE FileQuery(IPersistFile *self, REFIID id, void **out) { return IconQuery(&FromFile(self)->icon, id, out); }
static ULONG STDMETHODCALLTYPE FileAddRef(IPersistFile *self) { return IconAddRef(&FromFile(self)->icon); }
static ULONG STDMETHODCALLTYPE FileRelease(IPersistFile *self) { return IconRelease(&FromFile(self)->icon); }
static HRESULT STDMETHODCALLTYPE FileClass(IPersistFile *self, CLSID *id) { (void)self; if (!id) return E_POINTER; *id = ClsidIcon; return S_OK; }
static HRESULT STDMETHODCALLTYPE FileDirty(IPersistFile *self) { (void)self; return S_FALSE; }
static HRESULT STDMETHODCALLTYPE FileLoad(IPersistFile *self, LPCOLESTR path, DWORD mode)
{
    Icon *p = FromFile(self);
    (void)mode;
    if (!path) return E_POINTER;
    WCHAR *copy = _wcsdup(path);
    if (!copy) return E_OUTOFMEMORY;
    free(p->path); free(p->px);
    p->path = copy; p->px = NULL;
    return S_OK;
}
static HRESULT STDMETHODCALLTYPE FileSave(IPersistFile *self, LPCOLESTR path, BOOL remember) { (void)self; (void)path; (void)remember; return E_NOTIMPL; }
static HRESULT STDMETHODCALLTYPE FileSaved(IPersistFile *self, LPCOLESTR path) { (void)self; (void)path; return E_NOTIMPL; }
static HRESULT STDMETHODCALLTYPE FileCurrent(IPersistFile *self, LPOLESTR *path) { (void)self; if (path) *path = NULL; return E_NOTIMPL; }

static PictureIconVtbl IconVtbl = { IconQuery, IconAddRef, IconRelease, GetIconLocation, ExtractPicture };
static IPersistFileVtbl FileVtbl = { FileQuery, FileAddRef, FileRelease, FileClass, FileDirty, FileLoad, FileSave, FileSaved, FileCurrent };

static HRESULT NewIcon(REFIID id, void **out)
{
    Icon *p = calloc(1, sizeof *p);
    if (!p) return E_OUTOFMEMORY;
    p->icon.lpVtbl = &IconVtbl; p->file.lpVtbl = &FileVtbl; p->refs = 1;
    InterlockedIncrement(&g_live);
    HRESULT hr = IconQuery(&p->icon, id, out);
    IconRelease(&p->icon);
    return hr;
}

// ---- class factories ----

typedef struct { IClassFactory factory; HRESULT (*create)(REFIID, void **); } Maker;

static HRESULT STDMETHODCALLTYPE FactoryQuery(IClassFactory *self, REFIID id, void **out)
{
    if (!out) return E_POINTER;
    if (IsEqualIID(id, &IID_IUnknown) || IsEqualIID(id, &IID_IClassFactory)) { *out = self; return S_OK; }
    *out = NULL;
    return E_NOINTERFACE;
}
static ULONG STDMETHODCALLTYPE FactoryRef(IClassFactory *self) { (void)self; return 2; }   // static object
static HRESULT STDMETHODCALLTYPE CreateInstance(IClassFactory *self, IUnknown *outer, REFIID id, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    return outer ? CLASS_E_NOAGGREGATION : ((Maker *)self)->create(id, out);
}
static HRESULT STDMETHODCALLTYPE LockServer(IClassFactory *self, BOOL lock)
{
    (void)self;
    if (lock) InterlockedIncrement(&g_live); else InterlockedDecrement(&g_live);
    return S_OK;
}
static IClassFactoryVtbl FactoryVtbl = { FactoryQuery, FactoryRef, FactoryRef, CreateInstance, LockServer };
static Maker ThumbMaker = { { &FactoryVtbl }, NewProvider }, IconMaker = { { &FactoryVtbl }, NewIcon };

// The same decoder for Safelight itself (Core/Webp.cs): BGRA with straight alpha, made smaller if asked
__declspec(dllexport) int SafelightWebpSize(const uint8_t *data, size_t size, int *w, int *h, int *alpha)
{
    WebPBitstreamFeatures f;
    if (WebPGetFeatures(data, size, &f) != VP8_STATUS_OK || f.has_animation || f.width <= 0 || f.height <= 0) return 0;
    *w = f.width; *h = f.height; *alpha = f.has_alpha;
    return 1;
}

__declspec(dllexport) int SafelightWebp(const uint8_t *data, size_t size, uint8_t *to, int w, int h)
{
    WebPDecoderConfig c;
    if (!WebPInitDecoderConfig(&c) || WebPGetFeatures(data, size, &c.input) != VP8_STATUS_OK) return 0;
    if (w != c.input.width || h != c.input.height) { c.options.use_scaling = 1; c.options.scaled_width = w; c.options.scaled_height = h; }
    c.options.use_threads = 1;
    c.output.colorspace = MODE_BGRA;
    c.output.is_external_memory = 1;
    c.output.u.RGBA.rgba = to;
    c.output.u.RGBA.stride = w * 4;
    c.output.u.RGBA.size = (size_t)w * h * 4;
    VP8StatusCode r = WebPDecode(data, size, &c);
    WebPFreeDecBuffer(&c.output);
    return r == VP8_STATUS_OK;
}

// Animated WebP for Safelight, one frame at a time. The data must stay in place until the end
__declspec(dllexport) WebPAnimDecoder *SafelightAnimOpen(const uint8_t *data, size_t size, int *w, int *h, int *frames)
{
    WebPAnimDecoderOptions o;
    WebPData whole = { data, size };
    WebPAnimInfo i;
    if (!WebPAnimDecoderOptionsInit(&o)) return NULL;
    o.color_mode = MODE_BGRA; o.use_threads = 1;
    WebPAnimDecoder *d = WebPAnimDecoderNew(&whole, &o);
    if (!d) return NULL;
    if (!WebPAnimDecoderGetInfo(d, &i)) { WebPAnimDecoderDelete(d); return NULL; }
    *w = (int)i.canvas_width; *h = (int)i.canvas_height; *frames = (int)i.frame_count;
    return d;
}

// Copies the next frame (straight alpha) and gives the moment when it ends, in milliseconds from the start.
// 0 after the last frame, or when the rest is damaged: the next call starts from the beginning.
__declspec(dllexport) int SafelightAnimNext(WebPAnimDecoder *d, uint8_t *to, size_t size, int *until)
{
    uint8_t *px = NULL;
    if (!WebPAnimDecoderHasMoreFrames(d) || !WebPAnimDecoderGetNext(d, &px, until)) { WebPAnimDecoderReset(d); return 0; }
    memcpy(to, px, size);
    return 1;
}

__declspec(dllexport) void SafelightAnimClose(WebPAnimDecoder *d) { WebPAnimDecoderDelete(d); }

__declspec(dllexport) HRESULT STDMETHODCALLTYPE DllGetClassObject(REFCLSID cls, REFIID id, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (IsEqualCLSID(cls, &ClsidThumb)) return FactoryQuery(&ThumbMaker.factory, id, out);
    if (IsEqualCLSID(cls, &ClsidIcon)) return FactoryQuery(&IconMaker.factory, id, out);
    return CLASS_E_CLASSNOTAVAILABLE;
}
__declspec(dllexport) HRESULT STDMETHODCALLTYPE DllCanUnloadNow(void) { return g_live == 0 ? S_OK : S_FALSE; }
