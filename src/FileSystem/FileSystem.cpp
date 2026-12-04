#include "MountManager.h"
#include "StoryEngine.h"
#include <algorithm>
#include <atomic>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <sddl.h>
#include <set>
#include <share.h>
#include <sstream>
#include <winfsp/winfsp.h>

namespace
{
    struct FileNode
    {
        std::wstring name;
        std::string data;
        UINT64 id;
    };

    struct FileHandle
    {
        std::shared_ptr<FileNode> node;
        std::string bytes;
        std::string view;
        std::string reader;
        DWORD processId = 0;
        UINT64 id;
        bool root = false;
        bool dirty = false;
        bool bound = false;
        bool qualified = false;
        std::string role = "reader";
        std::string caller;
        std::mutex mutex;
    };

    std::unique_ptr<StoryEngine> story;
    std::unique_ptr<MountManager> mountManager;
    FSP_FILE_SYSTEM* fileSystem = nullptr;
    PSECURITY_DESCRIPTOR securityDescriptor = nullptr;
    ULONG securityLength = 0;
    std::wstring mountPath;
    std::wstring storyPath;
    std::wstring assetPath;
    std::wstring profilePath;
    std::wstring desktopPath;
    std::wstring fileName = L"hello.txt";
    FILE* logFile = nullptr;
    std::mutex logMutex;
    std::mutex filesMutex;
    std::mutex handlesMutex;
    std::map<std::wstring, std::shared_ptr<FileNode>> files;
    std::set<FileHandle*> openHandles;
    std::atomic<UINT64> nextFileId{10};
    std::atomic<UINT64> nextHandleId{0};
    UINT64 createdAt = 0;

    std::wstring ToLower(std::wstring text)
    {
        std::transform(text.begin(), text.end(), text.begin(), towlower);
        return text;
    }

    bool IsRoot(const std::wstring& name)
    {
        return name == L"\\";
    }

    bool IsFileName(const std::wstring& name)
    {
        return name.size() > 1 && name.size() < 180 && name[0] == L'\\' &&
               name.find_first_of(L"\\/:*?\"<>|", 1) == std::wstring::npos && name != L"\\." &&
               name != L"\\..";
    }

    bool IsPublicFile(const std::wstring& name)
    {
        return ToLower(name) == L"\\" + ToLower(fileName);
    }

    std::wstring MediaName(const std::wstring& extension)
    {
        return L"\\.jaf-" + std::filesystem::path(fileName).stem().wstring() + extension;
    }

    std::string MediaKind(const std::wstring& name)
    {
        auto lower = ToLower(name);
        if (lower == ToLower(MediaName(L".inspect.txt")))
        {
            return "text";
        }
        if (lower == ToLower(MediaName(L".png")))
        {
            return "image";
        }
        if (lower == ToLower(MediaName(L".wav")))
        {
            return "audio";
        }
        if (lower == ToLower(MediaName(L".mp4")))
        {
            return "video";
        }
        return "";
    }

    bool IsStoryFile(const std::wstring& name)
    {
        return IsPublicFile(name) || !MediaKind(name).empty();
    }

    UINT32 Attributes(const std::wstring& name)
    {
        if (IsRoot(name))
        {
            return FILE_ATTRIBUTE_DIRECTORY;
        }
        if (!MediaKind(name).empty())
        {
            return FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_HIDDEN;
        }
        return FILE_ATTRIBUTE_ARCHIVE;
    }

    std::string EscapeJson(const std::string& text)
    {
        std::string out = "\"";
        for (unsigned char character : text)
        {
            if (character == '"' || character == '\\')
            {
                out += '\\';
                out += character;
            }
            else if (character < 32)
            {
                char escaped[7];
                sprintf_s(escaped, "\\u%04x", character);
                out += escaped;
            }
            else
            {
                out += character;
            }
        }
        return out + '"';
    }

    void WriteLog(const char* operation, FileHandle* handle = nullptr, UINT64 offset = 0, ULONG requested = 0,
                  ULONG returned = 0, NTSTATUS status = 0)
    {
        std::lock_guard<std::mutex> lock(logMutex);
        SYSTEMTIME time;
        GetSystemTime(&time);
        char now[40];
        sprintf_s(now, "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ", time.wYear, time.wMonth, time.wDay, time.wHour,
                  time.wMinute, time.wSecond, time.wMilliseconds);
        auto path = handle && handle->node && !MediaKind(handle->node->name).empty()
                        ? mountPath + handle->node->name
                    : desktopPath.empty() ? mountPath + L"\\" + fileName
                                          : desktopPath;
        fprintf(
            logFile ? logFile : stderr,
            "{\"time\":\"%s\",\"op\":\"%s\",\"pid\":%lu,\"image\":%s,\"session\":%llu,\"path\":%s,\"offset\":"
            "%llu,\"requested\":%lu,\"returned\":%lu,\"personality\":%s,\"status\":\"%08lx\"}\n",
            now, operation, handle ? handle->processId : 0,
            EscapeJson(handle ? handle->reader : "filesystem").c_str(), handle ? handle->id : 0,
            EscapeJson(StoryEngine::ToUtf8(path)).c_str(), offset, requested, returned,
            EscapeJson(handle ? handle->view : "story").c_str(), (ULONG)status);
        fflush(logFile ? logFile : stderr);
    }

    void FillFileInfo(FileHandle* handle, FSP_FSCTL_FILE_INFO* info)
    {
        *info = {};
        info->FileAttributes = handle->root ? FILE_ATTRIBUTE_DIRECTORY : Attributes(handle->node->name);
        info->IndexNumber = handle->root ? 1 : handle->node->id;
        info->FileSize = handle->root
                             ? 0
                             : (!handle->bound && IsStoryFile(handle->node->name) ? StoryEngine::ViewSize
                                                                                  : handle->bytes.size());
        info->AllocationSize = (info->FileSize + 511) & ~UINT64(511);
        info->CreationTime = info->LastAccessTime = info->LastWriteTime = info->ChangeTime = createdAt;
    }

    void ReadCaller(FileHandle& handle)
    {
        handle.processId = FspFileSystemOperationProcessId();
        handle.caller = std::to_string(handle.processId);
        HANDLE p = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, handle.processId);
        if (!p)
        {
            handle.reader = "unknown";
            return;
        }
        wchar_t path[32768];
        DWORD n = 32768;
        if (QueryFullProcessImageNameW(p, 0, path, &n))
        {
            handle.reader = StoryEngine::ToUtf8(std::wstring(path, n));
        }
        else
        {
            handle.reader = "unknown";
        }
        FILETIME created, exited, kernel, user;
        if (GetProcessTimes(p, &created, &exited, &kernel, &user))
        {
            handle.caller +=
                ":" + std::to_string((UINT64(created.dwHighDateTime) << 32) | created.dwLowDateTime);
        }
        CloseHandle(p);
    }

    void Bind(FileHandle* handle, bool reading)
    {
        if (!handle->bound && !handle->root)
        {
            handle->bytes =
                story->Snapshot(handle->view, handle->caller, handle->role, reading && handle->qualified);
            handle->bound = true;
        }
    }

    NTSTATUS FileError()
    {
        try
        {
            throw;
        }
        catch (const std::bad_alloc&)
        {
            return STATUS_INSUFFICIENT_RESOURCES;
        }
        catch (const std::exception& error)
        {
            fprintf(stderr, "Story: %s\n", error.what());
            return STATUS_DATA_ERROR;
        }
        catch (...)
        {
            return STATUS_INTERNAL_ERROR;
        }
    }

    NTSTATUS GetSecurity(FSP_FILE_SYSTEM*, PVOID, PSECURITY_DESCRIPTOR out, SIZE_T* size)
    {
        if (!size)
        {
            return STATUS_SUCCESS;
        }
        auto cap = *size;
        *size = securityLength;
        if (!out)
        {
            return 0;
        }
        if (cap < securityLength)
        {
            return STATUS_BUFFER_OVERFLOW;
        }
        memcpy(out, securityDescriptor, securityLength);
        return 0;
    }

    NTSTATUS SecurityByName(FSP_FILE_SYSTEM* fileSystem, PWSTR name, PUINT32 attributes,
                            PSECURITY_DESCRIPTOR out, SIZE_T* size)
    {
        std::lock_guard<std::mutex> lock(filesMutex);
        if (!IsRoot(name) && !files.count(ToLower(name)))
        {
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        if (attributes)
        {
            *attributes = Attributes(name);
        }
        return GetSecurity(fileSystem, nullptr, out, size);
    }

    NTSTATUS Open(FSP_FILE_SYSTEM*, PWSTR name, UINT32 options, UINT32 access, PVOID* context,
                  FSP_FSCTL_FILE_INFO* info)
    {
        try
        {
            auto handle = std::make_unique<FileHandle>();
            handle->id = ++nextHandleId;
            handle->root = IsRoot(name);
            ReadCaller(*handle);
            auto profile = story->GetProfile(handle->reader);
            handle->view = profile.kind;
            handle->role = profile.role;
            handle->qualified = profile.known;
            auto alias = MediaKind(name);
            if (!alias.empty())
            {
                if (access &
                    (FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_ATTRIBUTES | FILE_WRITE_EA | DELETE))
                {
                    return STATUS_ACCESS_DENIED;
                }
                handle->view = alias;
                handle->qualified = true;
                if (ToLower(name) == ToLower(MediaName(L".inspect.txt")))
                {
                    handle->role = "inspector";
                }
            }
            auto reader = ToLower(StoryEngine::ToWide(handle->reader));
            auto readerName = std::filesystem::path(reader).filename().wstring();
            if (handle->processId <= 4 || readerName == L"explorer.exe" || readerName == L"searchindexer.exe")
            {
                handle->qualified = false;
            }
            handle->qualified = handle->qualified && (access & FILE_READ_DATA) != 0;
            if ((options & FILE_DIRECTORY_FILE) && !handle->root)
            {
                return STATUS_NOT_A_DIRECTORY;
            }
            if ((options & FILE_NON_DIRECTORY_FILE) && handle->root)
            {
                return STATUS_FILE_IS_A_DIRECTORY;
            }
            if (!handle->root)
            {
                std::lock_guard<std::mutex> lock(filesMutex);
                auto found = files.find(ToLower(name));
                if (found == files.end())
                {
                    return STATUS_OBJECT_NAME_NOT_FOUND;
                }
                handle->node = found->second;
                if (!IsStoryFile(name))
                {
                    handle->bytes = handle->node->data;
                    handle->bound = true;
                }
            }
            FillFileInfo(handle.get(), info);
            auto openInfo = FspFileSystemGetOpenFileInfo(info);
            std::wstring normalized;
            {
                std::lock_guard<std::mutex> lock(filesMutex);
                normalized = handle->root ? L"\\" : handle->node->name;
            }
            UINT16 length = (UINT16)(normalized.size() * sizeof(wchar_t));
            if (openInfo->NormalizedName && openInfo->NormalizedNameSize >= length)
            {
                memcpy(openInfo->NormalizedName, normalized.data(), length);
                openInfo->NormalizedNameSize = length;
            }
            WriteLog("open", handle.get());
            {
                std::lock_guard<std::mutex> lock(handlesMutex);
                openHandles.insert(handle.get());
            }
            *context = handle.release();
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS Create(FSP_FILE_SYSTEM* fileSystem, PWSTR name, UINT32 options, UINT32 access, UINT32,
                    PSECURITY_DESCRIPTOR, UINT64 allocation, PVOID* context, FSP_FSCTL_FILE_INFO* info)
    {
        if (!IsFileName(name) || options & FILE_DIRECTORY_FILE)
        {
            return STATUS_ACCESS_DENIED;
        }
        if (allocation > StoryEngine::MaxEdit)
        {
            return STATUS_DISK_FULL;
        }
        {
            std::lock_guard<std::mutex> lock(filesMutex);
            if (files.count(ToLower(name)))
            {
                return STATUS_OBJECT_NAME_COLLISION;
            }
            files[ToLower(name)] = std::make_shared<FileNode>(FileNode{name, "", ++nextFileId});
        }
        auto result = Open(fileSystem, name, options, access, context, info);
        if (NT_SUCCESS(result))
        {
            auto handle = (FileHandle*)*context;
            handle->bytes.clear();
            handle->bound = true;
            handle->dirty = true;
            FillFileInfo(handle, info);
        }
        return result;
    }

    void SaveChanges(FileHandle* handle)
    {
        if (!handle->dirty || handle->root)
        {
            return;
        }
        if (IsPublicFile(handle->node->name))
        {
            story->ApplyEdit(handle->view, handle->bytes);
            WriteLog("story-edit", handle);
        }
        else
        {
            std::lock_guard<std::mutex> lock(filesMutex);
            handle->node->data = handle->bytes;
        }
        handle->dirty = false;
    }

    NTSTATUS Overwrite(FSP_FILE_SYSTEM*, PVOID context, UINT32, BOOLEAN, UINT64 size,
                       FSP_FSCTL_FILE_INFO* info)
    {
        try
        {
            auto handle = (FileHandle*)context;
            std::lock_guard<std::mutex> lock(handle->mutex);
            if (!MediaKind(handle->node->name).empty())
            {
                return STATUS_ACCESS_DENIED;
            }
            if (size > StoryEngine::MaxEdit)
            {
                return STATUS_DISK_FULL;
            }
            handle->bytes.clear();
            handle->bound = true;
            handle->dirty = true;
            FillFileInfo(handle, info);
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    void Cleanup(FSP_FILE_SYSTEM*, PVOID context, PWSTR, ULONG flags)
    {
        auto handle = (FileHandle*)context;
        std::lock_guard<std::mutex> lock(handle->mutex);
        try
        {
            SaveChanges(handle);
            if ((flags & FspCleanupDelete) && !handle->root)
            {
                std::lock_guard<std::mutex> fileGuard(filesMutex);
                if (!IsStoryFile(handle->node->name))
                {
                    files.erase(ToLower(handle->node->name));
                }
            }
            WriteLog("cleanup", handle);
        }
        catch (...)
        {
            WriteLog("save-error", handle, 0, 0, 0, FileError());
        }
    }

    void Close(FSP_FILE_SYSTEM*, PVOID context)
    {
        auto handle = (FileHandle*)context;
        WriteLog("close", handle);
        {
            std::lock_guard<std::mutex> lock(handlesMutex);
            openHandles.erase(handle);
        }
        delete handle;
    }

    NTSTATUS Read(FSP_FILE_SYSTEM*, PVOID context, PVOID buffer, UINT64 offset, ULONG count,
                  PULONG transferred)
    {
        try
        {
            auto handle = (FileHandle*)context;
            std::lock_guard<std::mutex> lock(handle->mutex);
            *transferred = 0;
            if (handle->root)
            {
                return STATUS_FILE_IS_A_DIRECTORY;
            }
            if (count && !handle->bound && offset < StoryEngine::ViewSize)
            {
                Bind(handle, true);
            }
            auto size = handle->bound ? handle->bytes.size() : StoryEngine::ViewSize;
            if (count && offset >= size)
            {
                return STATUS_END_OF_FILE;
            }
            if (count)
            {
                *transferred = (ULONG)(std::min)(UINT64(count), UINT64(size) - offset);
                if (*transferred)
                {
                    memcpy(buffer, handle->bytes.data() + (size_t)offset, *transferred);
                }
            }
            WriteLog("read", handle, offset, count, *transferred);
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS Write(FSP_FILE_SYSTEM*, PVOID context, PVOID buffer, UINT64 offset, ULONG count, BOOLEAN append,
                   BOOLEAN constrained, PULONG transferred, FSP_FSCTL_FILE_INFO* info)
    {
        try
        {
            auto handle = (FileHandle*)context;
            std::lock_guard<std::mutex> lock(handle->mutex);
            *transferred = 0;
            if (handle->root)
            {
                return STATUS_FILE_IS_A_DIRECTORY;
            }
            if (!MediaKind(handle->node->name).empty())
            {
                return STATUS_ACCESS_DENIED;
            }
            if (!count)
            {
                *transferred = 0;
                FillFileInfo(handle, info);
                return 0;
            }
            Bind(handle, false);
            if (append)
            {
                offset = handle->bytes.size();
            }
            if (constrained)
            {
                if (offset >= handle->bytes.size())
                {
                    FillFileInfo(handle, info);
                    return 0;
                }
                count = (ULONG)(std::min)(UINT64(count), UINT64(handle->bytes.size()) - offset);
            }
            if (offset > StoryEngine::MaxEdit || count > StoryEngine::MaxEdit - offset)
            {
                return STATUS_DISK_FULL;
            }
            if (offset + count > handle->bytes.size())
            {
                handle->bytes.resize((size_t)offset + count, '\0');
            }
            if (count)
            {
                memcpy(handle->bytes.data() + (size_t)offset, buffer, count);
            }
            handle->dirty = true;
            *transferred = count;
            FillFileInfo(handle, info);
            WriteLog("write", handle, offset, count, count);
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS GetInfo(FSP_FILE_SYSTEM*, PVOID context, FSP_FSCTL_FILE_INFO* info)
    {
        auto handle = (FileHandle*)context;
        std::lock_guard<std::mutex> guard(handle->mutex);
        FillFileInfo(handle, info);
        return 0;
    }

    NTSTATUS SetSize(FSP_FILE_SYSTEM*, PVOID context, UINT64 size, BOOLEAN allocation,
                     FSP_FSCTL_FILE_INFO* info)
    {
        try
        {
            auto handle = (FileHandle*)context;
            std::lock_guard<std::mutex> guard(handle->mutex);
            if (!MediaKind(handle->node->name).empty())
            {
                return STATUS_ACCESS_DENIED;
            }
            if (size > StoryEngine::MaxEdit)
            {
                return STATUS_DISK_FULL;
            }
            auto current = handle->bound ? handle->bytes.size() : StoryEngine::ViewSize;
            if (size == current || (allocation && size > current))
            {
                FillFileInfo(handle, info);
                return 0;
            }
            Bind(handle, false);
            if (!allocation || size < handle->bytes.size())
            {
                handle->bytes.resize((size_t)size, '\0');
                handle->dirty = true;
            }
            FillFileInfo(handle, info);
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS Basic(FSP_FILE_SYSTEM*, PVOID context, UINT32, UINT64, UINT64, UINT64, UINT64,
                   FSP_FSCTL_FILE_INFO* info)
    {
        return GetInfo(nullptr, context, info);
    }

    NTSTATUS Flush(FSP_FILE_SYSTEM*, PVOID context, FSP_FSCTL_FILE_INFO* info)
    {
        try
        {
            if (context)
            {
                auto handle = (FileHandle*)context;
                std::lock_guard<std::mutex> guard(handle->mutex);
                SaveChanges(handle);
                if (info)
                {
                    FillFileInfo(handle, info);
                }
            }
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS CanDelete(FSP_FILE_SYSTEM*, PVOID context, PWSTR)
    {
        auto handle = (FileHandle*)context;
        return handle->root || !MediaKind(handle->node->name).empty() ? STATUS_ACCESS_DENIED : STATUS_SUCCESS;
    }

    NTSTATUS Rename(FSP_FILE_SYSTEM*, PVOID context, PWSTR oldName, PWSTR newName, BOOLEAN replace)
    {
        try
        {
            if (!IsFileName(newName) || !MediaKind(oldName).empty() || !MediaKind(newName).empty())
            {
                return STATUS_ACCESS_DENIED;
            }
            auto handle = (FileHandle*)context;
            std::lock_guard<std::mutex> guard(handle->mutex);
            Bind(handle, false);
            std::lock_guard<std::mutex> fileGuard(filesMutex);
            auto target = files.find(ToLower(newName));
            if (target != files.end() && !replace)
            {
                return STATUS_OBJECT_NAME_COLLISION;
            }
            if (IsPublicFile(newName))
            {
                story->ApplyEdit(StoryEngine::DetectFormat(handle->bytes), handle->bytes);
                WriteLog("story-replace", handle);
            }
            files.erase(ToLower(oldName));
            handle->node->name = newName;
            handle->node->data = handle->bytes;
            files[ToLower(newName)] = handle->node;
            handle->dirty = false;
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS ReadDirectory(FSP_FILE_SYSTEM*, PVOID context, PWSTR, PWSTR marker, PVOID buffer, ULONG length,
                           PULONG transferred)
    {
        try
        {
            auto handle = (FileHandle*)context;
            if (!handle->root)
            {
                return STATUS_NOT_A_DIRECTORY;
            }
            *transferred = 0;
            std::lock_guard<std::mutex> guard(filesMutex);
            for (auto& pair : files)
            {
                if (!MediaKind(pair.second->name).empty())
                {
                    continue;
                }
                auto name = pair.second->name.substr(1);
                if (marker && _wcsicmp(name.c_str(), marker) <= 0)
                {
                    continue;
                }
                std::vector<unsigned char> storage(sizeof(FSP_FSCTL_DIR_INFO) + (name.size() + 1) * 2);
                auto entry = (FSP_FSCTL_DIR_INFO*)storage.data();
                entry->Size = (UINT16)(offsetof(FSP_FSCTL_DIR_INFO, FileNameBuf) + name.size() * 2);
                entry->FileInfo.FileAttributes = FILE_ATTRIBUTE_ARCHIVE;
                entry->FileInfo.FileSize =
                    IsPublicFile(pair.second->name) ? StoryEngine::ViewSize : pair.second->data.size();
                entry->FileInfo.AllocationSize = (entry->FileInfo.FileSize + 511) & ~UINT64(511);
                entry->FileInfo.IndexNumber = pair.second->id;
                entry->FileInfo.CreationTime = entry->FileInfo.LastWriteTime = createdAt;
                memcpy(entry->FileNameBuf, name.data(), name.size() * 2);
                if (!FspFileSystemAddDirInfo(entry, buffer, length, transferred))
                {
                    return 0;
                }
            }
            FspFileSystemAddDirInfo(nullptr, buffer, length, transferred);
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS Volume(FSP_FILE_SYSTEM*, FSP_FSCTL_VOLUME_INFO* info)
    {
        *info = {};
        info->TotalSize = 64 * 1024 * 1024;
        info->FreeSize = 32 * 1024 * 1024;
        wcscpy_s(info->VolumeLabel, L"JAF");
        info->VolumeLabelLength = 6;
        return 0;
    }

    void DispatcherStopped(FSP_FILE_SYSTEM* f, BOOLEAN normal)
    {
        FspFileSystemStopServiceIfNecessary(f, normal);
    }

    FSP_FILE_SYSTEM_INTERFACE CreateCallbacks()
    {
        FSP_FILE_SYSTEM_INTERFACE callbacks{};
        callbacks.GetVolumeInfo = Volume;
        callbacks.GetSecurityByName = SecurityByName;
        callbacks.Create = Create;
        callbacks.Open = Open;
        callbacks.Overwrite = Overwrite;
        callbacks.Cleanup = Cleanup;
        callbacks.Close = Close;
        callbacks.Read = Read;
        callbacks.Write = Write;
        callbacks.Flush = Flush;
        callbacks.GetFileInfo = GetInfo;
        callbacks.SetBasicInfo = Basic;
        callbacks.SetFileSize = SetSize;
        callbacks.CanDelete = CanDelete;
        callbacks.Rename = Rename;
        callbacks.GetSecurity = GetSecurity;
        callbacks.ReadDirectory = ReadDirectory;
        callbacks.DispatcherStopped = DispatcherStopped;
        return callbacks;
    }

    auto callbacks = CreateCallbacks();

    NTSTATUS Start(FSP_SERVICE*, ULONG argc, PWSTR* argv)
    {
        try
        {
            std::wstring log;
            wchar_t module[32768];
            GetModuleFileNameW(nullptr, module, 32768);
            assetPath = (std::filesystem::path(module).parent_path() / L"assets").wstring();
            for (ULONG i = 1; i < argc; ++i)
            {
                std::wstring a = argv[i];
                if (a == L"--mount" && i + 1 < argc)
                {
                    mountPath = argv[++i];
                }
                else if (a == L"--name" && i + 1 < argc)
                {
                    fileName = argv[++i];
                }
                else if (a == L"--state" && i + 1 < argc)
                {
                    storyPath = argv[++i];
                }
                else if (a == L"--profiles" && i + 1 < argc)
                {
                    profilePath = argv[++i];
                }
                else if (a == L"--public-path" && i + 1 < argc)
                {
                    desktopPath = argv[++i];
                }
                else if (a == L"--log" && i + 1 < argc)
                {
                    log = argv[++i];
                }
                else
                {
                    return STATUS_INVALID_PARAMETER;
                }
            }
            if (storyPath.empty() || mountPath.empty() || fileName.empty() || fileName.size() > 80 ||
                !IsFileName(L"\\" + fileName))
            {
                return STATUS_INVALID_PARAMETER;
            }
            story = std::make_unique<StoryEngine>(storyPath, assetPath, profilePath);
            if (!log.empty())
            {
                logFile = _wfsopen(log.c_str(), L"wb", _SH_DENYNO);
                if (!logFile)
                {
                    return STATUS_ACCESS_DENIED;
                }
            }
            mountManager = std::make_unique<MountManager>();
            if (!mountManager->Prepare(mountPath))
            {
                fprintf(logFile ? logFile : stderr, "{\"op\":\"mount-error\",\"message\":%s}\n",
                        EscapeJson(StoryEngine::ToUtf8(mountManager->Message())).c_str());
                fflush(logFile ? logFile : stderr);
                return FspNtStatusFromWin32(mountManager->Error());
            }
            mountPath = mountManager->Path();
            HANDLE token;
            OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token);
            DWORD length = 0;
            GetTokenInformation(token, TokenUser, nullptr, 0, &length);
            std::vector<unsigned char> user(length);
            GetTokenInformation(token, TokenUser, user.data(), length, &length);
            CloseHandle(token);
            LPWSTR sid;
            ConvertSidToStringSidW(((TOKEN_USER*)user.data())->User.Sid, &sid);
            std::wstring sddl =
                L"O:" + std::wstring(sid) + L"G:" + sid + L"D:P(A;;FA;;;" + sid + L")(A;;FA;;;SY)";
            LocalFree(sid);
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1,
                                                                      &securityDescriptor, &securityLength))
            {
                return STATUS_ACCESS_DENIED;
            }
            FILETIME time;
            GetSystemTimeAsFileTime(&time);
            createdAt = (UINT64(time.dwHighDateTime) << 32) | time.dwLowDateTime;
            files[ToLower(L"\\" + fileName)] = std::make_shared<FileNode>(FileNode{L"\\" + fileName, "", 2});
            files[ToLower(MediaName(L".png"))] =
                std::make_shared<FileNode>(FileNode{MediaName(L".png"), "", 5});
            files[ToLower(MediaName(L".wav"))] =
                std::make_shared<FileNode>(FileNode{MediaName(L".wav"), "", 3});
            files[ToLower(MediaName(L".mp4"))] =
                std::make_shared<FileNode>(FileNode{MediaName(L".mp4"), "", 4});
            files[ToLower(MediaName(L".inspect.txt"))] =
                std::make_shared<FileNode>(FileNode{MediaName(L".inspect.txt"), "", 6});
            FSP_FSCTL_VOLUME_PARAMS p{};
            p.Version = sizeof(p);
            p.SectorSize = 512;
            p.SectorsPerAllocationUnit = 1;
            p.VolumeCreationTime = createdAt;
            p.VolumeSerialNumber = 0x4c494152;
            p.FileInfoTimeout = 0;
            p.CasePreservedNames = 1;
            p.UnicodeOnDisk = 1;
            p.PersistentAcls = 1;
            p.UmFileContextIsUserContext2 = 1;
            p.FlushAndPurgeOnCleanup = 1;
            wcscpy_s(p.FileSystemName, L"JAF");
            NTSTATUS status =
                FspFileSystemCreate(L"" FSP_FSCTL_DISK_DEVICE_NAME, &p, &callbacks, &fileSystem);
            if (NT_SUCCESS(status))
            {
                status = FspFileSystemSetMountPoint(fileSystem, mountPath.data());
            }
            if (NT_SUCCESS(status))
            {
                status = FspFileSystemStartDispatcher(fileSystem, 0);
            }
            if (!NT_SUCCESS(status))
            {
                if (fileSystem)
                {
                    FspFileSystemDelete(fileSystem);
                    fileSystem = nullptr;
                }
                return status;
            }
            WriteLog("mounted");
            return 0;
        }
        catch (...)
        {
            return FileError();
        }
    }

    NTSTATUS Stop(FSP_SERVICE*)
    {
        if (fileSystem)
        {
            FspFileSystemStopDispatcher(fileSystem);
            FspFileSystemDelete(fileSystem);
            fileSystem = nullptr;
        }
        std::lock_guard<std::mutex> l(handlesMutex);
        for (auto handle : openHandles)
        {
            WriteLog("close-on-unmount", handle);
            delete handle;
        }
        openHandles.clear();
        WriteLog("unmounted");
        return 0;
    }
}

int wmain(int argc, wchar_t** argv)
{
    try
    {
        if (argc >= 4 && (std::wstring(argv[1]) == L"--reset" || std::wstring(argv[1]) == L"--status" ||
                          std::wstring(argv[1]) == L"--import"))
        {
            std::wstring command = argv[1];
            if (std::wstring(argv[2]) != L"--state")
            {
                return 87;
            }
            StoryEngine story(argv[3], L"", L"");
            if (command == L"--reset")
            {
                story.Reset();
            }
            else if (command == L"--status")
            {
                puts(story.GetStatus().c_str());
            }
            else
            {
                if (argc != 5)
                {
                    return 87;
                }
                std::ifstream input(argv[4], std::ios::binary);
                if (!input)
                {
                    throw std::runtime_error("Import file is missing.");
                }
                input.seekg(0, std::ios::end);
                if (input.tellg() > StoryEngine::MaxEdit)
                {
                    throw std::runtime_error("Import exceeds 32 MiB.");
                }
                input.seekg(0);
                std::string bytes((std::istreambuf_iterator<char>(input)), {});
                story.ApplyEdit("auto", bytes);
            }
            return 0;
        }
        if (!NT_SUCCESS(FspLoad(nullptr)))
        {
            throw std::runtime_error("WinFsp Core is missing. Run setup.");
        }
        auto result = FspServiceRun(L"JAFStory", Start, Stop, nullptr);
        story.reset();
        mountManager.reset();
        if (securityDescriptor)
        {
            LocalFree(securityDescriptor);
        }
        if (logFile)
        {
            fclose(logFile);
        }
        return result;
    }
    catch (const std::exception& error)
    {
        fprintf(stderr, "%s\n", error.what());
        return 1;
    }
}
