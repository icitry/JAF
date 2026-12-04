#include "MountManager.h"
#include <cstdio>
#include <cwctype>
#include <shlobj.h>

namespace
{
    bool Equal(const std::wstring& a, const std::wstring& b)
    {
        return _wcsicmp(a.c_str(), b.c_str()) == 0;
    }

    bool FreeDrive(const std::wstring& drive)
    {
        wchar_t target[32768];
        if (QueryDosDeviceW(drive.c_str(), target, 32768))
        {
            return false;
        }
        return GetLastError() == ERROR_FILE_NOT_FOUND;
    }
} // namespace

MountManager::~MountManager()
{
    Release();
}

void MountManager::Release()
{
    for (HANDLE handle : guards_)
    {
        CloseHandle(handle);
    }
    guards_.clear();
    if (reservation_)
    {
        CloseHandle(reservation_);
        reservation_ = nullptr;
    }
}

bool MountManager::Fail(DWORD code, const std::wstring& message)
{
    error_ = code;
    message_ = message;
    Release();
    return false;
}

bool MountManager::IsDrive(const std::wstring& path)
{
    return path.size() == 2 && towupper(path[0]) >= L'D' && towupper(path[0]) <= L'Z' && path[1] == L':';
}

std::wstring MountManager::Desktop()
{
    PWSTR value = nullptr;
    HRESULT hr = SHGetKnownFolderPath(FOLDERID_Desktop, KF_FLAG_DEFAULT, nullptr, &value);
    if (FAILED(hr))
    {
        return {};
    }
    std::wstring path(value);
    CoTaskMemFree(value);
    while (path.size() > 3 && path.back() == L'\\')
    {
        path.pop_back();
    }
    return path;
}

std::wstring MountManager::Normalize(const std::wstring& requested)
{
    if (IsDrive(requested))
    {
        return {wchar_t(towupper(requested[0])), L':'};
    }
    if (requested.size() < 4 || !iswalpha(requested[0]) || requested[1] != L':' || requested[2] != L'\\')
    {
        return {};
    }
    if (requested.find_first_of(L"<>\"|?*") != std::wstring::npos ||
        requested.find(L':', 2) != std::wstring::npos)
    {
        return {};
    }
    wchar_t full[32768];
    DWORD size = GetFullPathNameW(requested.c_str(), 32768, full, nullptr);
    if (!size || size >= 32768)
    {
        return {};
    }
    std::wstring path(full);
    while (path.size() > 3 && path.back() == L'\\')
    {
        path.pop_back();
    }

    for (size_t i = 3; i <= path.size(); ++i)
    {
        if (i == path.size() || path[i] == L'\\')
        {
            if (i && (path[i - 1] == L'.' || path[i - 1] == L' '))
            {
                return {};
            }
        }
    }
    return path;
}

std::wstring MountManager::ControlKey(const std::wstring& requested)
{
    std::wstring path = Normalize(requested);
    if (path.empty())
    {
        return {};
    }
    if (IsDrive(path))
    {
        return std::wstring(1, path[0]);
    }
    unsigned long long hash = 14695981039346656037ull;
    for (wchar_t ch : path)
    {
        hash ^= (unsigned)towupper(ch);
        hash *= 1099511628211ull;
    }
    wchar_t key[40];
    swprintf_s(key, L"Dir_%016llx", hash);
    return key;
}

bool MountManager::Validate(const std::wstring& requested)
{
    Release();
    path_ = Normalize(requested);
    directory_ = !IsDrive(path_);
    if (path_.empty())
    {
        return Fail(ERROR_BAD_PATHNAME,
                    L"Use a D:–Z: drive letter or a fully qualified local directory path.");
    }
    if (directory_)
    {
        if (path_.size() < 4 || path_.size() > 240)
        {
            return Fail(ERROR_BAD_PATHNAME,
                        L"Directory mount must be a dedicated local subfolder, at most 240 characters.");
        }
        std::wstring desktop = Normalize(Desktop());
        if (!desktop.empty() && Equal(path_, desktop))
        {
            return Fail(ERROR_ACCESS_DENIED, L"The Desktop root cannot be used as a mount point.");
        }
        DWORD attributes = GetFileAttributesW(path_.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES)
        {
            return Fail(ERROR_ALREADY_EXISTS, L"Mount folder already exists. It is left untouched; choose a "
                                              L"new dedicated folder or a free drive.");
        }
        if (GetLastError() != ERROR_FILE_NOT_FOUND)
        {
            return Fail(GetLastError(), L"Mount destination or its parent cannot be validated.");
        }
        wchar_t root[] = {path_[0], L':', L'\\', 0};
        wchar_t fileSystem[32];
        DWORD flags = 0;
        if (!GetVolumeInformationW(root, nullptr, 0, nullptr, nullptr, &flags, fileSystem, 32) ||
            _wcsicmp(fileSystem, L"NTFS") || !(flags & FILE_SUPPORTS_REPARSE_POINTS))
        {
            return Fail(ERROR_NOT_SUPPORTED, L"Directory mounts require a validated local NTFS destination; "
                                             L"use a drive-letter fallback here.");
        }
        std::wstring parent = path_.substr(0, path_.find_last_of(L'\\'));
        if (parent.size() == 2)
        {
            parent += L'\\';
        }

        for (size_t end = 3;;)
        {
            std::wstring ancestor = end >= parent.size() ? parent : parent.substr(0, end);
            HANDLE handle = CreateFileW(ancestor.c_str(), FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY,
                                        FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                                        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            if (handle == INVALID_HANDLE_VALUE)
            {
                return Fail(GetLastError(),
                            L"An ancestor cannot be safely locked; use a drive-letter fallback.");
            }
            guards_.push_back(handle);
            BY_HANDLE_FILE_INFORMATION info{};
            if (!GetFileInformationByHandle(handle, &info) ||
                !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
                (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
            {
                return Fail(ERROR_REPARSE_TAG_INVALID,
                            L"Reparse-point or redirected ancestry is not used for a directory mount.");
            }
            if (end >= parent.size())
            {
                break;
            }
            end = parent.find(L'\\', end + 1);
            if (end == std::wstring::npos)
            {
                end = parent.size();
            }
        }
    }
    else if (!FreeDrive(path_))
    {
        return Fail(ERROR_ALREADY_EXISTS, L"The requested drive letter is occupied or could not be checked.");
    }
    std::wstring name = L"Local\\JAFMount_" + ControlKey(path_);
    reservation_ = CreateEventW(nullptr, TRUE, FALSE, name.c_str());
    DWORD status = GetLastError();
    if (!reservation_)
    {
        return Fail(status, L"Cannot reserve the requested mount target.");
    }
    if (status == ERROR_ALREADY_EXISTS)
    {
        return Fail(ERROR_ALREADY_EXISTS, L"Another host already owns this mount target.");
    }
    error_ = ERROR_SUCCESS;
    return true;
}

bool MountManager::Prepare(const std::wstring& requested)
{
    if (!Validate(requested))
    {
        return false;
    }
    message_.clear();
    return true;
}
