// Pictures in Explorer for Windows that cannot show them itself. Two small COM objects:
//   Thumbnail provider: the standard one of Windows goes first. What it cannot do is decoded here (WebP, libwebp)
//                       or by "Safelight.exe --thumbnail" (everything else).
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

// ext gets the extension of the file: some formats have no signature to tell them by
static HRESULT ReadAll(IStream *s, uint8_t **data, size_t *size, WCHAR ext[16])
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
    if (st.cbSize.QuadPart == 0 || st.cbSize.QuadPart > MaxFile) return E_FAIL;
    size_t total = (size_t)st.cbSize.QuadPart, got = 0;
    uint8_t *buf = malloc(total);
    if (!buf) return E_OUTOFMEMORY;
    while (got < total) {
        ULONG n = 0;
        hr = IStream_Read(s, buf + got, (ULONG)(total - got), &n);
        if (FAILED(hr) || n == 0) break;
        got += n;
    }
    if (got < total) { free(buf); return FAILED(hr) ? hr : E_FAIL; }
    *data = buf; *size = total;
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
    uint8_t *data; size_t size; WCHAR ext[16];
    HRESULT hr = IStream_Seek(p->stream, start, STREAM_SEEK_SET, NULL);
    if (SUCCEEDED(hr)) hr = ReadAll(p->stream, &data, &size, ext);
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
    if (n == 0) { free(p->path); free(p); InterlockedDecrement(&g_live); }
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

static HRESULT STDMETHODCALLTYPE GetIconLocation(PictureIcon *self, UINT flags, PWSTR name, UINT cch, int *index, UINT *out)
{
    Icon *p = (Icon *)self;
    (void)flags;
    if (!name || !index || !out || cch < 40) return E_INVALIDARG;
    WIN32_FILE_ATTRIBUTE_DATA a;
    // Files that are only in the cloud are not downloaded for the sake of an icon
    if (!p->path || !GetFileAttributesExW(p->path, GetFileExInfoStandard, &a)
        || (a.dwFileAttributes & (FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS))) {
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
    _snwprintf(name, cch, L"safelight:%016llx", h);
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
    int l = LOWORD(sizes), s = HIWORD(sizes), w = 0, h = 0;
    if (l <= 0) l = GetSystemMetrics(SM_CXICON);
    if (s <= 0) s = GetSystemMetrics(SM_CXSMICON);
    if (l > 256) l = 256;
    if (s > 256) s = 256;
    if (large) *large = NULL;
    if (small_) *small_ = NULL;
    int most = large && l > s ? l : s;
    BYTE *px = p->path ? Thumbnail(p->path, most <= 96 ? 96 : 256, &w, &h) : NULL;
    if (px) {
        if (large) *large = MakeIcon(px, w, h, w * 4, l);
        if (small_) *small_ = MakeIcon(px, w, h, w * 4, s);
        free(px);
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
    free(p->path);
    p->path = copy;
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

__declspec(dllexport) HRESULT STDMETHODCALLTYPE DllGetClassObject(REFCLSID cls, REFIID id, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (IsEqualCLSID(cls, &ClsidThumb)) return FactoryQuery(&ThumbMaker.factory, id, out);
    if (IsEqualCLSID(cls, &ClsidIcon)) return FactoryQuery(&IconMaker.factory, id, out);
    return CLASS_E_CLASSNOTAVAILABLE;
}
__declspec(dllexport) HRESULT STDMETHODCALLTYPE DllCanUnloadNow(void) { return g_live == 0 ? S_OK : S_FALSE; }
