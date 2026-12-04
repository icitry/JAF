#pragma once
#include <string>
#include <vector>
#include <windows.h>

class MountManager
{
public:
    ~MountManager();
    MountManager() = default;
    MountManager(const MountManager&) = delete;
    MountManager& operator=(const MountManager&) = delete;
    bool Prepare(const std::wstring& requested);

    const std::wstring& Path() const
    {
        return path_;
    }

    bool Directory() const
    {
        return directory_;
    }

    DWORD Error() const
    {
        return error_;
    }

    const std::wstring& Message() const
    {
        return message_;
    }

    static bool IsDrive(const std::wstring& path);
    static std::wstring Desktop();
    static std::wstring Normalize(const std::wstring& path);
    static std::wstring ControlKey(const std::wstring& path);

private:
    bool Validate(const std::wstring& path);
    bool Fail(DWORD code, const std::wstring& message);
    void Release();
    std::wstring path_, message_;
    bool directory_ = false;
    DWORD error_ = ERROR_SUCCESS;
    HANDLE reservation_ = nullptr;
    std::vector<HANDLE> guards_;
};
