// The upscalers' common base, see Upscaler.h

#include "Upscaler.h"

#include <windows.h>

namespace Upscaling
{
    bool Upscaler::EnsureContext(ID3D12Device* device, const Size& size, const Frame& frame, bool& created)
    {
        created = false;
        const uint32_t variant = ContextVariant(frame);
        if (m_hasContext && m_size == size && m_variant == variant) return true;
        Release();
        if (!CreateContext(device, size, frame)) return false;
        m_hasContext = true;
        m_size = size;
        m_variant = variant;
        created = true;
        return true;
    }

    void Upscaler::Release()
    {
        if (!m_hasContext) return;
        WaitIdle();
        DestroyContext();
        m_hasContext = false;
        m_size = Size();
    }

    void Upscaler::DeviceLost()
    {
        ForgetContext();
        m_hasContext = false;
        m_size = Size();
    }

    void Upscaler::Log(const std::string& text) const
    {
        Upscaling::Log(std::string(Name()) + ": " + text);
    }

    bool Upscaler::Fail(const std::string& error)
    {
        m_error = error;
        Log(error);
        return false;
    }

    std::wstring Upscaler::PluginDirectory()
    {
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCWSTR>(&CreateFsrUpscaler), &self);
        wchar_t path[MAX_PATH] = {};
        GetModuleFileNameW(self, path, MAX_PATH);
        std::wstring directory(path);
        return directory.substr(0, directory.find_last_of(L"\\/") + 1);
    }

    std::string Upscaler::Narrow(const std::wstring& text)
    {
        const int size = WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
        std::string result(size > 0 ? size : 0, '\0');
        if (size > 0) WideCharToMultiByte(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), result.data(), size, nullptr, nullptr);
        return result;
    }
}
