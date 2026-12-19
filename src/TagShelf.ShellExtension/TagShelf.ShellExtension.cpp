// TagShelf Windows 11 File Explorer Context Menu Extension (IExplorerCommand)
// Zero external dependencies (pure Win32 + COM + Shell32 + Shlwapi, static CRT /MT).
//
// Exposed COM classes (declared in packaging/msix/AppxManifest.xml):
//   - OpenInTagShelfCommand  {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C01}  (Directory & Directory\Background)
//   - EditWithTagShelfCommand {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C02} (Supported photo & video files)

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <shlobj.h>
#include <unknwn.h>
#include <atomic>
#include <string>
#include <vector>

namespace
{
#ifdef TAGSHELF_LOCAL_DEV
    // Local side-by-side test build (WizardWork.TagShelf.Local)
    // {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C11}
    constexpr CLSID CLSID_OpenInTagShelf =
        { 0x6f9a2c41, 0x8b3e, 0x4d7a, { 0x9c, 0x12, 0x5e, 0x8f, 0x0a, 0x1b, 0x2c, 0x11 } };

    // {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C12}
    constexpr CLSID CLSID_EditWithTagShelf =
        { 0x6f9a2c41, 0x8b3e, 0x4d7a, { 0x9c, 0x12, 0x5e, 0x8f, 0x0a, 0x1b, 0x2c, 0x12 } };

    constexpr const wchar_t* kOpenCommandTitle = L"Open in TagShelf (Local)";
    constexpr const wchar_t* kEditCommandTitle = L"Edit with TagShelf (Local)";
#else
    // {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C01}
    constexpr CLSID CLSID_OpenInTagShelf =
        { 0x6f9a2c41, 0x8b3e, 0x4d7a, { 0x9c, 0x12, 0x5e, 0x8f, 0x0a, 0x1b, 0x2c, 0x01 } };

    // {6F9A2C41-8B3E-4D7A-9C12-5E8F0A1B2C02}
    constexpr CLSID CLSID_EditWithTagShelf =
        { 0x6f9a2c41, 0x8b3e, 0x4d7a, { 0x9c, 0x12, 0x5e, 0x8f, 0x0a, 0x1b, 0x2c, 0x02 } };

    constexpr const wchar_t* kOpenCommandTitle = L"Open in TagShelf";
    constexpr const wchar_t* kEditCommandTitle = L"Edit with TagShelf";
#endif

    constexpr size_t kMaxCommandLineChars = 32000;

    HMODULE g_moduleHandle = nullptr;
    std::atomic<long> g_dllRefCount{ 0 };

    HRESULT DuplicateCoTaskMemString(const wchar_t* source, PWSTR* outString)
    {
        if (!outString) return E_POINTER;
        *outString = nullptr;
        if (!source) return E_INVALIDARG;

        const size_t length = wcslen(source) + 1;
        auto* buffer = static_cast<wchar_t*>(CoTaskMemAlloc(length * sizeof(wchar_t)));
        if (!buffer) return E_OUTOFMEMORY;

        memcpy(buffer, source, length * sizeof(wchar_t));
        *outString = buffer;
        return S_OK;
    }

    std::wstring GetTagShelfExePath()
    {
        wchar_t modulePath[MAX_PATH * 4]{};
        DWORD copied = GetModuleFileNameW(g_moduleHandle, modulePath, ARRAYSIZE(modulePath));
        if (copied == 0 || copied >= ARRAYSIZE(modulePath))
        {
            return {};
        }

        std::wstring path(modulePath, copied);
        size_t slash = path.find_last_of(L"\\/");
        if (slash == std::wstring::npos)
        {
            return {};
        }

        return path.substr(0, slash + 1) + L"TagShelf.exe";
    }

    std::wstring QuoteCommandLineArg(const std::wstring& arg)
    {
        if (!arg.empty() && arg.find_first_of(L" \t\"") == std::wstring::npos)
        {
            return arg;
        }

        std::wstring quoted;
        quoted.reserve(arg.size() + 4);
        quoted.push_back(L'"');

        size_t backslashes = 0;
        for (wchar_t ch : arg)
        {
            if (ch == L'\\')
            {
                ++backslashes;
            }
            else if (ch == L'"')
            {
                quoted.append(backslashes * 2 + 1, L'\\');
                quoted.push_back(L'"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    quoted.append(backslashes, L'\\');
                    backslashes = 0;
                }
                quoted.push_back(ch);
            }
        }

        if (backslashes > 0)
        {
            quoted.append(backslashes * 2, L'\\');
        }
        quoted.push_back(L'"');
        return quoted;
    }

    bool IsSupportedMediaExtension(const std::wstring& filePath)
    {
        static constexpr const wchar_t* kSupportedExtensions[] = {
            L".jpg", L".jpeg", L".png", L".tiff", L".tif",
            L".webp", L".heic", L".heif", L".avif", L".bmp",
            L".mp4", L".mov", L".m4v", L".webm", L".mkv"
        };

        const wchar_t* ext = PathFindExtensionW(filePath.c_str());
        if (!ext || *ext == L'\0') return false;

        for (const wchar_t* candidate : kSupportedExtensions)
        {
            if (_wcsicmp(ext, candidate) == 0)
            {
                return true;
            }
        }
        return false;
    }

    bool TryGetFileSystemPath(IShellItem* item, std::wstring& outPath)
    {
        if (!item) return false;
        PWSTR rawPath = nullptr;
        HRESULT hr = item->GetDisplayName(SIGDN_FILESYSPATH, &rawPath);
        if (FAILED(hr) || !rawPath) return false;

        outPath.assign(rawPath);
        CoTaskMemFree(rawPath);
        return !outPath.empty();
    }

    bool TryGetCurrentFolderFromSite(IUnknown* site, std::wstring& outFolderPath)
    {
        if (!site) return false;

        IServiceProvider* serviceProvider = nullptr;
        if (FAILED(site->QueryInterface(IID_PPV_ARGS(&serviceProvider))) || !serviceProvider)
        {
            return false;
        }

        IShellBrowser* shellBrowser = nullptr;
        HRESULT hr = serviceProvider->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&shellBrowser));
        serviceProvider->Release();
        if (FAILED(hr) || !shellBrowser) return false;

        IShellView* shellView = nullptr;
        hr = shellBrowser->QueryActiveShellView(&shellView);
        shellBrowser->Release();
        if (FAILED(hr) || !shellView) return false;

        IFolderView* folderView = nullptr;
        hr = shellView->QueryInterface(IID_PPV_ARGS(&folderView));
        shellView->Release();
        if (FAILED(hr) || !folderView) return false;

        IPersistFolder2* persistFolder = nullptr;
        hr = folderView->GetFolder(IID_PPV_ARGS(&persistFolder));
        folderView->Release();
        if (FAILED(hr) || !persistFolder) return false;

        PIDLIST_ABSOLUTE folderPidl = nullptr;
        hr = persistFolder->GetCurFolder(&folderPidl);
        persistFolder->Release();
        if (FAILED(hr) || !folderPidl) return false;

        wchar_t pathBuffer[MAX_PATH * 4]{};
        bool resolved = SHGetPathFromIDListEx(folderPidl, pathBuffer, ARRAYSIZE(pathBuffer), GPFIDL_DEFAULT) != FALSE;
        CoTaskMemFree(folderPidl);

        if (resolved && pathBuffer[0] != L'\0')
        {
            outFolderPath.assign(pathBuffer);
            return true;
        }
        return false;
    }

    HRESULT LaunchTagShelf(const std::wstring& arguments)
    {
        const std::wstring exePath = GetTagShelfExePath();
        if (exePath.empty()) return E_FAIL;

        std::wstring commandLine = QuoteCommandLineArg(exePath);
        if (!arguments.empty())
        {
            commandLine.push_back(L' ');
            commandLine.append(arguments);
        }

        std::vector<wchar_t> mutableCommandLine(commandLine.begin(), commandLine.end());
        mutableCommandLine.push_back(L'\0');

        STARTUPINFOW startupInfo{};
        startupInfo.cb = sizeof(startupInfo);
        PROCESS_INFORMATION processInfo{};

        BOOL created = CreateProcessW(
            exePath.c_str(),
            mutableCommandLine.data(),
            nullptr,
            nullptr,
            FALSE,
            CREATE_UNICODE_ENVIRONMENT,
            nullptr,
            nullptr,
            &startupInfo,
            &processInfo);

        if (!created)
        {
            return HRESULT_FROM_WIN32(GetLastError());
        }

        CloseHandle(processInfo.hThread);
        CloseHandle(processInfo.hProcess);
        return S_OK;
    }

    class BaseTagShelfCommand : public IExplorerCommand, public IObjectWithSite
    {
    public:
        BaseTagShelfCommand()
        {
            g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
        }

        virtual ~BaseTagShelfCommand()
        {
            if (_site)
            {
                _site->Release();
                _site = nullptr;
            }
            g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
        }

        // IUnknown
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            *ppv = nullptr;

            if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IExplorerCommand))
            {
                *ppv = static_cast<IExplorerCommand*>(this);
            }
            else if (IsEqualIID(riid, IID_IObjectWithSite))
            {
                *ppv = static_cast<IObjectWithSite*>(this);
            }
            else
            {
                return E_NOINTERFACE;
            }

            AddRef();
            return S_OK;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return static_cast<ULONG>(_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            long remaining = _refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
            if (remaining == 0)
            {
                delete this;
            }
            return static_cast<ULONG>(remaining);
        }

        // IObjectWithSite
        IFACEMETHODIMP SetSite(IUnknown* pUnkSite) override
        {
            if (_site)
            {
                _site->Release();
                _site = nullptr;
            }
            _site = pUnkSite;
            if (_site)
            {
                _site->AddRef();
            }
            return S_OK;
        }

        IFACEMETHODIMP GetSite(REFIID riid, void** ppvSite) override
        {
            if (!ppvSite) return E_POINTER;
            *ppvSite = nullptr;
            if (!_site) return E_FAIL;
            return _site->QueryInterface(riid, ppvSite);
        }

        // IExplorerCommand shared defaults
        IFACEMETHODIMP GetIcon(IShellItemArray*, PWSTR* ppszIcon) override
        {
            std::wstring exePath = GetTagShelfExePath();
            if (exePath.empty()) return E_FAIL;
            exePath.append(L",0");
            return DuplicateCoTaskMemString(exePath.c_str(), ppszIcon);
        }

        IFACEMETHODIMP GetToolTip(IShellItemArray*, PWSTR* ppszInfotip) override
        {
            if (ppszInfotip) *ppszInfotip = nullptr;
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
        {
            if (!pFlags) return E_POINTER;
            *pFlags = ECF_DEFAULT;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override
        {
            if (ppEnum) *ppEnum = nullptr;
            return E_NOTIMPL;
        }

    protected:
        IUnknown* _site = nullptr;

    private:
        std::atomic<long> _refCount{ 1 };
    };

    class OpenInTagShelfCommand final : public BaseTagShelfCommand
    {
    public:
        IFACEMETHODIMP GetTitle(IShellItemArray*, PWSTR* ppszName) override
        {
            return DuplicateCoTaskMemString(kOpenCommandTitle, ppszName);
        }

        IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
        {
            if (!pguidCommandName) return E_POINTER;
            *pguidCommandName = CLSID_OpenInTagShelf;
            return S_OK;
        }

        IFACEMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL, EXPCMDSTATE* pCmdState) override
        {
            if (!pCmdState) return E_POINTER;
            std::wstring folderPath;
            *pCmdState = TryResolveTargetFolder(psiItemArray, folderPath) ? ECS_ENABLED : ECS_HIDDEN;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
        {
            std::wstring folderPath;
            if (!TryResolveTargetFolder(psiItemArray, folderPath))
            {
                return E_FAIL;
            }

            return LaunchTagShelf(L"--open-folder " + QuoteCommandLineArg(folderPath));
        }

    private:
        bool TryResolveTargetFolder(IShellItemArray* psiItemArray, std::wstring& outFolderPath) const
        {
            if (psiItemArray)
            {
                DWORD count = 0;
                if (SUCCEEDED(psiItemArray->GetCount(&count)) && count > 0)
                {
                    if (count != 1) return false;

                    IShellItem* item = nullptr;
                    if (FAILED(psiItemArray->GetItemAt(0, &item)) || !item) return false;

                    SFGAOF attrs = 0;
                    bool isFileSystemFolder = SUCCEEDED(item->GetAttributes(SFGAO_FOLDER | SFGAO_FILESYSTEM, &attrs))
                        && (attrs & (SFGAO_FOLDER | SFGAO_FILESYSTEM)) == (SFGAO_FOLDER | SFGAO_FILESYSTEM);
                    bool gotPath = isFileSystemFolder && TryGetFileSystemPath(item, outFolderPath);
                    item->Release();
                    return gotPath;
                }
            }

            // Directory\Background right-click passes an empty/null item array; resolve via site.
            return TryGetCurrentFolderFromSite(_site, outFolderPath);
        }
    };

    class EditWithTagShelfCommand final : public BaseTagShelfCommand
    {
    public:
        IFACEMETHODIMP GetTitle(IShellItemArray*, PWSTR* ppszName) override
        {
            return DuplicateCoTaskMemString(kEditCommandTitle, ppszName);
        }

        IFACEMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
        {
            if (!pguidCommandName) return E_POINTER;
            *pguidCommandName = CLSID_EditWithTagShelf;
            return S_OK;
        }

        IFACEMETHODIMP GetState(IShellItemArray* psiItemArray, BOOL, EXPCMDSTATE* pCmdState) override
        {
            if (!pCmdState) return E_POINTER;
            *pCmdState = HasAnySupportedFile(psiItemArray) ? ECS_ENABLED : ECS_HIDDEN;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* psiItemArray, IBindCtx*) override
        {
            if (!psiItemArray) return E_INVALIDARG;

            DWORD count = 0;
            if (FAILED(psiItemArray->GetCount(&count)) || count == 0)
            {
                return E_FAIL;
            }

            std::wstring args = L"--edit";
            bool addedAny = false;

            for (DWORD index = 0; index < count; ++index)
            {
                IShellItem* item = nullptr;
                if (FAILED(psiItemArray->GetItemAt(index, &item)) || !item) continue;

                std::wstring filePath;
                bool ok = TryGetFileSystemPath(item, filePath) && IsSupportedMediaExtension(filePath);
                item->Release();
                if (!ok) continue;

                std::wstring quoted = QuoteCommandLineArg(filePath);
                if (args.size() + 1 + quoted.size() > kMaxCommandLineChars)
                {
                    break;
                }
                args.push_back(L' ');
                args.append(quoted);
                addedAny = true;
            }

            if (!addedAny) return E_FAIL;
            return LaunchTagShelf(args);
        }

    private:
        static bool HasAnySupportedFile(IShellItemArray* psiItemArray)
        {
            if (!psiItemArray) return false;

            DWORD count = 0;
            if (FAILED(psiItemArray->GetCount(&count)) || count == 0) return false;

            for (DWORD index = 0; index < count; ++index)
            {
                IShellItem* item = nullptr;
                if (FAILED(psiItemArray->GetItemAt(index, &item)) || !item) continue;

                std::wstring filePath;
                bool matched = TryGetFileSystemPath(item, filePath) && IsSupportedMediaExtension(filePath);
                item->Release();
                if (matched) return true;
            }
            return false;
        }
    };

    class TagShelfClassFactory final : public IClassFactory
    {
    public:
        explicit TagShelfClassFactory(const CLSID& clsid) : _clsid(clsid)
        {
            g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
        }

        ~TagShelfClassFactory()
        {
            g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
        }

        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            *ppv = nullptr;
            if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory))
            {
                *ppv = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override
        {
            return static_cast<ULONG>(_refCount.fetch_add(1, std::memory_order_relaxed) + 1);
        }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            long remaining = _refCount.fetch_sub(1, std::memory_order_acq_rel) - 1;
            if (remaining == 0)
            {
                delete this;
            }
            return static_cast<ULONG>(remaining);
        }

        IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override
        {
            if (!ppv) return E_POINTER;
            *ppv = nullptr;
            if (pUnkOuter) return CLASS_E_NOAGGREGATION;

            BaseTagShelfCommand* command = nullptr;
            if (IsEqualCLSID(_clsid, CLSID_OpenInTagShelf))
            {
                command = new (std::nothrow) OpenInTagShelfCommand();
            }
            else if (IsEqualCLSID(_clsid, CLSID_EditWithTagShelf))
            {
                command = new (std::nothrow) EditWithTagShelfCommand();
            }
            else
            {
                return CLASS_E_CLASSNOTAVAILABLE;
            }

            if (!command) return E_OUTOFMEMORY;

            HRESULT hr = command->QueryInterface(riid, ppv);
            command->Release();
            return hr;
        }

        IFACEMETHODIMP LockServer(BOOL fLock) override
        {
            if (fLock)
            {
                g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
            }
            else
            {
                g_dllRefCount.fetch_sub(1, std::memory_order_relaxed);
            }
            return S_OK;
        }

    private:
        CLSID _clsid;
        std::atomic<long> _refCount{ 1 };
    };
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ulReasonForCall, LPVOID)
{
    if (ulReasonForCall == DLL_PROCESS_ATTACH)
    {
        g_moduleHandle = hModule;
        DisableThreadLibraryCalls(hModule);
    }
    return TRUE;
}

STDAPI DllCanUnloadNow()
{
    return g_dllRefCount.load(std::memory_order_acquire) == 0 ? S_OK : S_FALSE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;

    if (!IsEqualCLSID(rclsid, CLSID_OpenInTagShelf) && !IsEqualCLSID(rclsid, CLSID_EditWithTagShelf))
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto* factory = new (std::nothrow) TagShelfClassFactory(rclsid);
    if (!factory) return E_OUTOFMEMORY;

    HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}
