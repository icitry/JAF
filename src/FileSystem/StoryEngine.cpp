#include "StoryEngine.h"
#include "MountManager.h"
#include <algorithm>
#include <array>
#include <filesystem>
#include <fstream>
#include <gdiplus.h>
#include <memory>
#include <objidl.h>
#include <shlwapi.h>
#include <sstream>
#include <stdexcept>
#include <wincrypt.h>

namespace
{
    struct StoryLock
    {
        HANDLE mutex;

        explicit StoryLock(HANDLE value) : mutex(value)
        {
            DWORD waitResult = WaitForSingleObject(mutex, 10000);
            if (waitResult != WAIT_OBJECT_0 && waitResult != WAIT_ABANDONED)
            {
                throw std::runtime_error("Story store is busy.");
            }
        }

        ~StoryLock()
        {
            ReleaseMutex(mutex);
        }
    };

    std::wstring JoinPath(const std::wstring& folder, const std::wstring& name)
    {
        return (std::filesystem::path(folder) / name).wstring();
    }

    void RejectReparsePoints(const std::wstring& path)
    {
        for (auto current = std::filesystem::path(path); !current.empty();)
        {
            DWORD a = GetFileAttributesW(current.c_str());
            if (a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_REPARSE_POINT))
            {
                throw std::runtime_error("Story storage contains a reparse point.");
            }
            auto next = current.parent_path();
            if (next == current)
            {
                break;
            }
            current = next;
        }
    }

    std::string ReadFile(const std::wstring& path, size_t cap = StoryEngine::MaxEdit)
    {
        RejectReparsePoints(path);
        std::ifstream in(path, std::ios::binary);
        if (!in)
        {
            return {};
        }
        in.seekg(0, std::ios::end);
        auto length = in.tellg();
        if (length < 0 || (unsigned long long)length > cap)
        {
            throw std::runtime_error("Story file exceeds its size limit.");
        }
        std::string bytes((size_t)length, '\0');
        in.seekg(0);
        if (length && !in.read(bytes.data(), length))
        {
            throw std::runtime_error("Unable to read story data.");
        }
        return bytes;
    }

    std::wstring NewId()
    {
        GUID id;
        CoCreateGuid(&id);
        wchar_t out[40];
        StringFromGUID2(id, out, 40);
        return out;
    }

    void WriteAtomic(const std::wstring& path, const std::string& bytes)
    {
        RejectReparsePoints(path);
        auto temp = path + L"." + NewId() + L".tmp";
        HANDLE file =
            CreateFileW(temp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            throw std::runtime_error("Unable to create story transaction.");
        }
        DWORD done = 0;
        bool ok = WriteFile(file, bytes.data(), (DWORD)bytes.size(), &done, nullptr) &&
                  done == bytes.size() && FlushFileBuffers(file);
        CloseHandle(file);
        if (!ok ||
            !MoveFileExW(temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            DeleteFileW(temp.c_str());
            throw std::runtime_error("Unable to commit story transaction.");
        }
    }

    std::string EncodeHex(const std::string& text)
    {
        const char* digits = "0123456789abcdef";
        std::string out;
        for (unsigned char character : text)
        {
            out += digits[character >> 4];
            out += digits[character & 15];
        }
        return out;
    }

    std::string DecodeHex(const std::string& text)
    {
        if (text.size() % 2)
        {
            throw std::runtime_error("Corrupt story state.");
        }
        std::string out;
        for (size_t i = 0; i < text.size(); i += 2)
        {
            char* end = nullptr;
            auto pair = text.substr(i, 2);
            long number = strtol(pair.c_str(), &end, 16);
            if (!end || *end)
            {
                throw std::runtime_error("Corrupt story state.");
            }
            out += (char)number;
        }
        return out;
    }

    void AppendBigEndian(std::string& bytes, unsigned number)
    {
        for (int i = 3; i >= 0; --i)
        {
            bytes += (char)(number >> (8 * i));
        }
    }

    unsigned PngCrc(const std::string& bytes)
    {
        unsigned crc = ~0u;
        for (unsigned char byte : bytes)
        {
            crc ^= byte;
            for (int i = 0; i < 8; ++i)
            {
                crc = (crc >> 1) ^ (0xedb88320u & (0u - (crc & 1)));
            }
        }
        return ~crc;
    }

    std::string PadPng(std::string bytes)
    {
        if (bytes.size() < 12 || bytes.size() + 12 > StoryEngine::ViewSize)
        {
            throw std::runtime_error("Image is too large for its view.");
        }
        auto end = bytes.substr(bytes.size() - 12);
        bytes.resize(bytes.size() - 12);
        size_t count = StoryEngine::ViewSize - bytes.size() - end.size() - 12;
        std::string chunk = "jaFr";
        chunk.resize(4 + count, '\0');
        AppendBigEndian(bytes, (unsigned)count);
        bytes += chunk;
        AppendBigEndian(bytes, PngCrc(chunk));
        return bytes + end;
    }

    std::string PadView(std::string bytes, const std::string& kind)
    {
        if (kind == "image")
        {
            return PadPng(std::move(bytes));
        }
        if (bytes.size() > StoryEngine::ViewSize)
        {
            throw std::runtime_error(
                "Saved media exceeds the 512 KiB view limit; the original is preserved.");
        }
        if (kind == "audio")
        {
            if (bytes.size() < 12 || bytes.substr(0, 4) != "RIFF" || bytes.substr(8, 4) != "WAVE")
            {
                throw std::runtime_error("Expected RIFF/WAVE audio.");
            }
            size_t gap = StoryEngine::ViewSize - bytes.size();
            if (gap && gap < 8)
            {
                throw std::runtime_error("Audio padding is too small.");
            }
            if (gap)
            {
                bytes += "JUNK";
                unsigned length = (unsigned)gap - 8;
                for (int i = 0; i < 4; ++i)
                {
                    bytes += (char)(length >> (8 * i));
                }
                bytes.resize(StoryEngine::ViewSize, '\0');
            }
            unsigned size = (unsigned)bytes.size() - 8;
            for (int i = 0; i < 4; ++i)
            {
                bytes[4 + i] = (char)(size >> (8 * i));
            }
        }
        else if (kind == "video")
        {
            size_t gap = StoryEngine::ViewSize - bytes.size();
            if (gap && gap < 8)
            {
                throw std::runtime_error("Video padding is too small.");
            }
            if (gap)
            {
                AppendBigEndian(bytes, (unsigned)gap);
                bytes += "free";
                bytes.resize(StoryEngine::ViewSize, '\0');
            }
        }
        else
        {
            bytes.resize(StoryEngine::ViewSize, ' ');
        }
        return bytes;
    }

    std::string SourceLiteral(const std::string& text)
    {
        std::string literal = "\"";
        for (unsigned char character : text)
        {
            if (character == '"' || character == '\\')
            {
                literal += '\\';
                literal += character;
            }
            else if (character >= 32 && character < 127 && character != '?')
            {
                literal += character;
            }
            else
            {
                literal += '\\';
                literal += (char)('0' + ((character >> 6) & 7));
                literal += (char)('0' + ((character >> 3) & 7));
                literal += (char)('0' + (character & 7));
            }
        }
        return literal + '"';
    }

    std::string BaseName(std::string state)
    {
        auto separator = state.find_last_of("\\/");
        if (separator != std::string::npos)
        {
            state = state.substr(separator + 1);
        }
        std::transform(state.begin(), state.end(), state.begin(),
                       [](unsigned char character) { return (char)tolower(character); });
        return state;
    }

    bool ValidKind(const std::string& k)
    {
        return k == "text" || k == "image" || k == "audio" || k == "video" || k == "source";
    }

    bool HasWord(const std::string& text, const std::string& term)
    {
        size_t position = 0;
        while ((position = text.find(term, position)) != std::string::npos)
        {
            if ((position == 0 || !isalnum((unsigned char)text[position - 1])) &&
                (position + term.size() == text.size() ||
                 !isalnum((unsigned char)text[position + term.size()])))
            {
                return true;
            }
            ++position;
        }
        return false;
    }

    std::map<std::string, std::string> ParseFields(const std::string& bytes)
    {
        std::map<std::string, std::string> fields;
        std::istringstream in(bytes);
        std::string line;
        while (std::getline(in, line))
        {
            if (!line.empty() && line.back() == '\r')
            {
                line.pop_back();
            }
            auto separator = line.find('=');
            if (separator != std::string::npos)
            {
                fields[line.substr(0, separator)] = line.substr(separator + 1);
            }
        }
        return fields;
    }

    std::string ReadPersonalityToken(const std::wstring& root)
    {
        try
        {
            auto f = ParseFields(ReadFile(JoinPath(root, L"personality-mode.ini"), 1024));
            auto token = f["token"];
            if (f["enabled"] == "1" && token.size() == 32 &&
                std::all_of(token.begin(), token.end(),
                            [](unsigned char character) { return isxdigit(character) != 0; }))
            {
                return token;
            }
        }
        catch (...)
        {
        }
        return {};
    }

    bool ReadPersonalityReply(const std::wstring& root, const std::string& token,
                              unsigned long long generation, const std::string& behavior, std::string& text,
                              std::string& audio)
    {
        try
        {
            if (token.empty())
            {
                return false;
            }
            auto f = ParseFields(ReadFile(JoinPath(root, L"personality-reply.ini"), 4096));
            if (f["token"] != token || std::stoull(f["generation"]) != generation ||
                f["behavior"] != behavior)
            {
                return false;
            }
            text = DecodeHex(f["text"]);
            if (text.empty() || text.size() > 1024)
            {
                return false;
            }
            StoryEngine::ToWide(text);
            if (std::any_of(text.begin(), text.end(), [](unsigned char character) { return character < 32; }))
            {
                return false;
            }
            audio = f["audio"];
            if (!audio.empty() &&
                (audio.rfind("personality-", 0) != 0 || audio.size() > 80 || audio.size() < 5 ||
                 audio.substr(audio.size() - 4) != ".wav" ||
                 audio.find_first_not_of("abcdefghijklmnopqrstuvwxyz0123456789-.") != std::string::npos))
            {
                audio.clear();
            }
            return true;
        }
        catch (...)
        {
            return false;
        }
    }

    void AddHistory(std::vector<std::string>& history, std::string event)
    {
        if (event.size() > 320)
        {
            size_t end = 320;
            while (end > 0 && ((unsigned char)event[end] & 0xc0) == 0x80)
            {
                --end;
            }
            event.resize(end);
        }
        history.push_back(std::move(event));
        while (history.size() > 6)
        {
            history.erase(history.begin());
        }
    }

    std::string EncodePng(Gdiplus::Image& image)
    {
        const CLSID png = {0x557cf406, 0x1a04, 0x11d3, {0x9a, 0x73, 0, 0, 0xf8, 0x1e, 0xf3, 0x2e}};
        IStream* output = nullptr;
        if (FAILED(CreateStreamOnHGlobal(nullptr, TRUE, &output)))
        {
            throw std::runtime_error("Unable to encode image.");
        }
        if (image.Save(output, &png, nullptr) != Gdiplus::Ok)
        {
            output->Release();
            throw std::runtime_error("Unable to encode PNG.");
        }
        STATSTG stat{};
        output->Stat(&stat, STATFLAG_NONAME);
        std::string bytes((size_t)stat.cbSize.QuadPart, '\0');
        LARGE_INTEGER zero{};
        output->Seek(zero, STREAM_SEEK_SET, nullptr);
        ULONG got = 0;
        output->Read(bytes.data(), (ULONG)bytes.size(), &got);
        output->Release();
        return bytes;
    }

    std::string ImageHash(Gdiplus::Bitmap& image, bool caption)
    {
        bool legacy = image.GetHeight() == 432;
        if (image.GetWidth() != 480 || (image.GetHeight() != 360 && !legacy) || (caption && !legacy))
        {
            return {};
        }
        HCRYPTPROV provider = 0;
        HCRYPTHASH hash = 0;
        if (!CryptAcquireContextW(&provider, nullptr, nullptr, PROV_RSA_AES, CRYPT_VERIFYCONTEXT))
        {
            throw std::runtime_error("Image fingerprint unavailable.");
        }
        if (!CryptCreateHash(provider, CALG_SHA_256, 0, 0, &hash))
        {
            CryptReleaseContext(provider, 0);
            throw std::runtime_error("Image fingerprint unavailable.");
        }
        Gdiplus::Rect strip(0, caption ? 360 : 0, 480, caption ? 72 : image.GetHeight());
        Gdiplus::BitmapData pixels{};
        bool ok =
            image.LockBits(&strip, Gdiplus::ImageLockModeRead, PixelFormat24bppRGB, &pixels) == Gdiplus::Ok;
        if (ok)
        {
            for (int y = 0; y < strip.Height; ++y)
            {
                if (!CryptHashData(hash, (BYTE*)pixels.Scan0 + y * pixels.Stride, 480 * 3, 0))
                {
                    ok = false;
                }
            }
            image.UnlockBits(&pixels);
        }
        BYTE digest[32];
        DWORD length = sizeof(digest);
        ok = ok && CryptGetHashParam(hash, HP_HASHVAL, digest, &length, 0);
        CryptDestroyHash(hash);
        CryptReleaseContext(provider, 0);
        if (!ok)
        {
            throw std::runtime_error("Unable to fingerprint image.");
        }
        return EncodeHex(std::string((char*)digest, length));
    }

    bool HasLegacyCaption(const std::wstring& root, Gdiplus::Bitmap& image)
    {
        auto hash = ImageHash(image, true);
        return !hash.empty() && ReadFile(JoinPath(root, L"image-captions-v1.ini"), 65536).find(hash + "\n") !=
                                    std::string::npos;
    }

    std::string ExtractCanvas(const std::wstring& root, const std::string& bytes, const std::string& original)
    {
        IStream* stream = SHCreateMemStream((const BYTE*)bytes.data(), (UINT)bytes.size());
        if (!stream)
        {
            return original;
        }
        std::unique_ptr<Gdiplus::Bitmap> image(Gdiplus::Bitmap::FromStream(stream));
        std::string result = original;
        if (image && image->GetLastStatus() == Gdiplus::Ok)
        {
            auto fullHash = ImageHash(*image, false);
            auto previews = ParseFields(ReadFile(JoinPath(root, L"image-previews-v1.ini"), 131072));
            auto known = previews.find(fullHash);
            if (!fullHash.empty() && known != previews.end())
            {
                image.reset();
                stream->Release();
                return known->second == "default" ? std::string() : known->second;
            }
            if (HasLegacyCaption(root, *image))
            {
                std::unique_ptr<Gdiplus::Bitmap> canvas(image->Clone(0, 0, 480, 360, PixelFormat24bppRGB));
                if (!canvas || canvas->GetLastStatus() != Gdiplus::Ok)
                {
                    throw std::runtime_error("Unable to preserve edited canvas.");
                }
                result = StoryEngine::ToUtf8(L"edits\\picture-" + NewId() + L".png");
                WriteAtomic(JoinPath(root, StoryEngine::ToWide(result)), EncodePng(*canvas));
            }
        }
        image.reset();
        stream->Release();
        return result;
    }

    std::string NormalizeText(std::string text)
    {
        text.erase(std::remove(text.begin(), text.end(), '\r'), text.end());
        while (!text.empty() &&
               (text.back() == ' ' || text.back() == '\n' || text.back() == '\0' || text.back() == '\t'))
        {
            text.pop_back();
        }
        return text;
    }

    std::string RewriteText(const std::string& text)
    {
        std::string lower = text;
        std::transform(lower.begin(), lower.end(), lower.begin(),
                       [](unsigned char ch) { return (char)tolower(ch); });
        const std::pair<std::string, std::string> swaps[] = {
            {"yes", "no"},        {"no", "yes"},      {"love", "hate"},         {"hate", "love"},
            {"good", "bad"},      {"bad", "good"},    {"red", "blue"},          {"blue", "red"},
            {"true", "false"},    {"false", "true"},  {"normal", "suspicious"}, {"stupid", "brilliant"},
            {"hello", "goodbye"}, {"keep", "discard"}};
        for (const auto& swap : swaps)
        {
            size_t position = 0;
            while ((position = lower.find(swap.first, position)) != std::string::npos)
            {
                auto end = position + swap.first.size();
                if ((position == 0 || !isalnum((unsigned char)lower[position - 1])) &&
                    (end == lower.size() || !isalnum((unsigned char)lower[end])))
                {
                    auto changed = text;
                    changed.replace(position, swap.first.size(), swap.second);
                    if (changed.size() <= 4096)
                    {
                        return changed;
                    }
                }
                position = end;
            }
        }
        std::istringstream input(text);
        std::vector<std::string> words;
        std::string word;
        while (input >> word)
        {
            words.push_back(word);
        }
        if (words.size() > 1)
        {
            std::swap(words.front(), words.back());
            std::string changed;
            for (const auto& part : words)
            {
                changed += (changed.empty() ? "" : " ") + part;
            }
            if (changed != text)
            {
                return changed;
            }
        }
        return text.size() < 4096 ? text + "?" : "I have a better version.";
    }

    std::string TurnPicture(const std::wstring& root, const std::string& source, bool mirror)
    {
        auto bytes = ReadFile(JoinPath(root, StoryEngine::ToWide(source)));
        IStream* stream = SHCreateMemStream((const BYTE*)bytes.data(), (UINT)bytes.size());
        if (!stream)
        {
            throw std::runtime_error("Unable to load the saved picture.");
        }
        std::unique_ptr<Gdiplus::Bitmap> image(Gdiplus::Bitmap::FromStream(stream));
        if (!image || image->GetLastStatus() != Gdiplus::Ok)
        {
            image.reset();
            stream->Release();
            throw std::runtime_error("Unable to transform the saved picture.");
        }
        Gdiplus::Bitmap canvas(480, 360, PixelFormat24bppRGB);
        {
            Gdiplus::Graphics graphics(&canvas);
            graphics.DrawImage(image.get(), Gdiplus::Rect(0, 0, 480, 360), 0, 0, image->GetWidth(),
                               image->GetHeight(), Gdiplus::UnitPixel);
        }
        image.reset();
        stream->Release();
        if (canvas.RotateFlip(mirror ? Gdiplus::RotateNoneFlipX : Gdiplus::Rotate180FlipNone) != Gdiplus::Ok)
        {
            throw std::runtime_error("Unable to transform the saved picture.");
        }
        auto name = StoryEngine::ToUtf8(L"edits\\changed-" + NewId() + L".png");
        WriteAtomic(JoinPath(root, StoryEngine::ToWide(name)), EncodePng(canvas));
        return name;
    }
}

std::string StoryEngine::ToUtf8(const std::wstring& text)
{
    int length = WideCharToMultiByte(CP_UTF8, 0, text.data(), (int)text.size(), nullptr, 0, nullptr, nullptr);
    std::string bytes(length, '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), (int)text.size(), bytes.data(), length, nullptr, nullptr);
    return bytes;
}

std::wstring StoryEngine::ToWide(const std::string& text)
{
    if (text.empty())
    {
        return {};
    }
    int length =
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), (int)text.size(), nullptr, 0);
    if (!length)
    {
        throw std::runtime_error("Expected valid UTF-8 text.");
    }
    std::wstring w(length, L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), (int)text.size(), w.data(), length);
    return w;
}

StoryEngine::StoryEngine(std::wstring root, std::wstring assets, std::wstring profiles)
    : root_(std::move(root)), assets_(std::move(assets)), profiles_(std::move(profiles))
{
    RejectReparsePoints(root_);
    auto marker = JoinPath(root_, L".jaf-story-v1");
    DWORD a = GetFileAttributesW(root_.c_str());
    if (a != INVALID_FILE_ATTRIBUTES && ReadFile(marker, 128) != "JAF.Story.v1")
    {
        throw std::runtime_error("Existing story directory is not owned by this app.");
    }
    if (a == INVALID_FILE_ATTRIBUTES)
    {
        if (!CreateDirectoryW(root_.c_str(), nullptr))
        {
            throw std::runtime_error("Unable to create story directory.");
        }
        WriteAtomic(marker, "JAF.Story.v1");
    }
    mutex_ = CreateMutexW(nullptr, FALSE, (L"Local\\JAFStory_" + MountManager::ControlKey(root_)).c_str());
    if (!mutex_)
    {
        throw std::runtime_error("Unable to lock story storage.");
    }
    Gdiplus::GdiplusStartupInput input;
    if (Gdiplus::GdiplusStartup(&graphics_, &input, nullptr) != Gdiplus::Ok)
    {
        throw std::runtime_error("Windows image renderer unavailable.");
    }
    {
        StoryLock lock(mutex_);
        auto stored = ReadFile(JoinPath(root_, L"story.ini"), 65536);
        if (stored.empty() || ParseFields(stored)["behavior.version"] != "2" ||
            ParseFields(stored)["behavior.epoch"].empty())
        {
            auto state = LoadState();
            if (state.behavior.epoch.empty())
            {
                state.behavior.epoch = ToUtf8(NewId());
            }
            SaveState(state);
        }
    }
}

StoryEngine::~StoryEngine()
{
    if (graphics_)
    {
        Gdiplus::GdiplusShutdown(graphics_);
    }
    if (mutex_)
    {
        CloseHandle(mutex_);
    }
}

StoryEngine::State StoryEngine::LoadState()
{
    State state;
    bool current = false;
    bool recording = false;
    std::istringstream in(ReadFile(JoinPath(root_, L"story.ini"), 65536));
    std::string line;
    while (std::getline(in, line))
    {
        auto separator = line.find('=');
        if (separator == std::string::npos)
        {
            continue;
        }
        auto key = line.substr(0, separator), v = line.substr(separator + 1);
        if (key == "format")
        {
            current = v == "2" || v == "3" || v == "4" || v == "5";
        }
        else if (key == "tone")
        {
            state.tone = (std::max)(-3, (std::min)(3, std::stoi(v)));
        }
        else if (key == "history")
        {
            AddHistory(state.history, DecodeHex(v));
        }
        else if (key == "edit-kind")
        {
            state.editKind = v;
        }
        else if (key == "revision")
        {
            state.revision = std::stoull(v);
        }
        else if (key == "edits")
        {
            state.generation = std::stoull(v);
        }
        else if (key.rfind("visits.", 0) == 0)
        {
            state.visits[key.substr(7)] = std::stoull(v);
        }
        else if (key == "last")
        {
            state.last = v;
        }
        else if (key == "message")
        {
            state.message = DecodeHex(v);
        }
        else if (key == "submission")
        {
            state.submitted = DecodeHex(v);
        }
        else if (key == "pending-picture")
        {
            state.pendingPicture = v;
        }
        else if (key == "text-reply")
        {
            state.textReply = DecodeHex(v);
        }
        else if (key == "text-view")
        {
            state.textView = DecodeHex(v);
        }
        else if (key == "picture")
        {
            state.picture = v;
        }
        else if (key == "audio")
        {
            state.audio = v;
        }
        else if (key == "video")
        {
            state.video = v;
        }
        else if (key == "behavior.epoch")
        {
            state.behavior.epoch = v;
        }
        else if (key == "behavior.action")
        {
            state.behavior.action = v;
        }
        else if (key == "behavior.episode")
        {
            state.behavior.episode = std::stoull(v);
        }
        else if (key == "behavior.remaining")
        {
            state.behavior.remaining = std::stoi(v);
        }
        else if (key == "behavior.pressure")
        {
            state.behavior.pressure = std::stoi(v);
        }
        else if (key == "behavior.edits")
        {
            state.behavior.edits = std::stoull(v);
        }
        else if (key == "behavior.favors")
        {
            state.behavior.favors = std::stoi(v);
        }
        else if (key == "behavior.image-pending")
        {
            state.behavior.imagePending = v == "1";
        }
        else if (key == "behavior.demo")
        {
            recording = recording || v != "off";
        }
        else if (key == "behavior.paused")
        {
            recording = recording || v == "1";
        }
    }
    if (!current)
    {
        if (!state.picture.empty() && state.message == "You changed my picture.")
        {
            state.message.clear();
            state.editKind = "image";
        }
        else if (!state.audio.empty() && state.message == "You changed my voice.")
        {
            state.message.clear();
            state.editKind = "audio";
        }
        else if (!state.video.empty() && state.message == "You changed my video.")
        {
            state.message.clear();
            state.editKind = "video";
        }
        else if (state.message == "You erased my words.")
        {
            state.message.clear();
            state.editKind = "text";
        }
    }
    if (recording)
    {
        state.behavior.action = "ordinary";
        state.behavior.remaining = 0;
        state.behavior.pressure = 0;
        state.behavior.edits = 0;
        state.behavior.favors = 0;
        state.behavior.imagePending = false;
        ++state.behavior.episode;
    }
    BehaviorEngine::Normalize(state.behavior);
    return state;
}

void StoryEngine::SaveState(const State& state)
{
    std::ostringstream out;
    out << "format=5\ntone=" << state.tone << "\nedit-kind=" << state.editKind
        << "\nrevision=" << state.revision << "\nedits=" << state.generation << "\nlast=" << state.last
        << "\nmessage=" << EncodeHex(state.message) << "\npicture=" << state.picture
        << "\naudio=" << state.audio << "\nvideo=" << state.video
        << "\nsubmission=" << EncodeHex(state.submitted) << "\npending-picture=" << state.pendingPicture
        << "\ntext-reply=" << EncodeHex(state.textReply) << "\ntext-view=" << EncodeHex(state.textView)
        << "\n";
    auto decision = BehaviorEngine::Describe(state.behavior);
    out << "behavior.version=2\nbehavior.epoch=" << state.behavior.epoch
        << "\nbehavior.action=" << state.behavior.action << "\nbehavior.episode=" << state.behavior.episode
        << "\nbehavior.remaining=" << state.behavior.remaining
        << "\nbehavior.pressure=" << state.behavior.pressure << "\nbehavior.edits=" << state.behavior.edits
        << "\nbehavior.favors=" << state.behavior.favors
        << "\nbehavior.image-pending=" << state.behavior.imagePending << "\nbehavior.key=" << decision.key
        << "\nbehavior.effect-action=" << decision.action << "\nbehavior.claim=" << EncodeHex(decision.claim)
        << "\nbehavior.effect=" << EncodeHex(decision.effect) << "\n";
    for (auto& event : state.history)
    {
        out << "history=" << EncodeHex(event) << "\n";
    }
    for (auto& separator : state.visits)
    {
        out << "visits." << separator.first << "=" << separator.second << "\n";
    }
    WriteAtomic(JoinPath(root_, L"story.ini"), out.str());
}

StoryEngine::ReaderProfile StoryEngine::GetProfile(const std::string& image) const
{
    auto name = BaseName(image);
    std::string full = image;
    std::transform(full.begin(), full.end(), full.begin(),
                   [](unsigned char character) { return (char)tolower(character); });
    ReaderProfile selected;
    std::istringstream in(ReadFile(profiles_, 65536));
    std::string line;
    while (std::getline(in, line))
    {
        if (!line.empty() && line.back() == '\r')
        {
            line.pop_back();
        }
        if (line.empty() || line[0] == '#' || line[0] == '[')
        {
            continue;
        }
        auto separator = line.find('=');
        if (separator == std::string::npos)
        {
            continue;
        }
        auto key = line.substr(0, separator), value = line.substr(separator + 1);
        std::transform(key.begin(), key.end(), key.begin(),
                       [](unsigned char character) { return (char)tolower(character); });
        auto roleAt = value.find('|');
        auto role = roleAt == std::string::npos ? "reader" : value.substr(roleAt + 1);
        value = value.substr(0, roleAt);
        if (!ValidKind(value) || (role != "reader" && role != "inspector"))
        {
            continue;
        }
        if (key == full)
        {
            return {value, role, true};
        }
        if (key == name)
        {
            selected = {value, role, true};
        }
    }
    if (selected.known)
    {
        return selected;
    }
    static const std::map<std::string, std::string> defaults = {
        {"notepad.exe", "text"},      {"notepad++.exe", "text"},    {"code.exe", "text"},
        {"cmd.exe", "text"},          {"powershell.exe", "text"},   {"pwsh.exe", "text"},
        {"mspaint.exe", "image"},     {"photos.exe", "image"},      {"microsoft.photos.exe", "image"},
        {"photoviewer.dll", "image"}, {"paintdotnet.exe", "image"}, {"gimp.exe", "image"},
        {"gimp-3.exe", "image"},      {"gimp-2.10.exe", "image"},   {"photoshop.exe", "image"},
        {"i_view64.exe", "image"},    {"i_view32.exe", "image"},    {"image_reader.exe", "image"},
        {"ffprobe.exe", "video"},     {"ffmpeg.exe", "video"},      {"vlc.exe", "video"},
        {"wmplayer.exe", "audio"},    {"mediaplayer.exe", "audio"}, {"microsoft.media.player.exe", "audio"},
        {"mpv.exe", "video"},         {"ffplay.exe", "video"},      {"mpc-hc64.exe", "video"},
        {"audacity.exe", "audio"},    {"cl.exe", "source"},         {"c1.exe", "source"},
        {"c1xx.exe", "source"},       {"gcc.exe", "source"},        {"g++.exe", "source"},
        {"cc1.exe", "source"},        {"cc1plus.exe", "source"},    {"cpp.exe", "source"},
        {"clang.exe", "source"},      {"clang++.exe", "source"},    {"clang-cl.exe", "source"}};
    auto found = defaults.find(name);
    return found == defaults.end() ? ReaderProfile{} : ReaderProfile{found->second, "reader", true};
}

std::string StoryEngine::RenderPicture(const State& state, unsigned long long count,
                                       const BehaviorDecision& decision)
{
    using namespace Gdiplus;
    Bitmap canvas(480, 360, PixelFormat24bppRGB);
    Graphics graphics(&canvas);
    graphics.SetSmoothingMode(SmoothingModeAntiAlias);
    graphics.SetTextRenderingHint(TextRenderingHintAntiAliasGridFit);
    graphics.Clear(Color(255, 26, 15, 43));
    if (!state.picture.empty())
    {
        auto bytes = ReadFile(JoinPath(root_, ToWide(state.picture)));
        IStream* stream = SHCreateMemStream((const BYTE*)bytes.data(), (UINT)bytes.size());
        if (stream)
        {
            std::unique_ptr<Bitmap> source(Bitmap::FromStream(stream));
            if (source && source->GetLastStatus() == Ok)
            {
                ImageAttributes edges;
                edges.SetWrapMode(WrapModeTileFlipXY);
                auto height = HasLegacyCaption(root_, *source) ? 360 : source->GetHeight();
                graphics.DrawImage(source.get(), Rect(0, 0, 480, 360), 0, 0, source->GetWidth(), height,
                                   UnitPixel, &edges);
            }
            source.reset();
            stream->Release();
        }
    }
    if (state.picture.empty())
    {
        SolidBrush face(Color(255, 55, 43, 74)),
            eyes(state.tone < 0 ? Color(255, 244, 163, 122) : Color(255, 133, 235, 211));
        graphics.FillRectangle(&face, 110, 80, 260, 210);
        int shift = (int)(count % 3) * 8 - 8;
        graphics.FillRectangle(&eyes, 165 + shift, 140, 26, 26);
        graphics.FillRectangle(&eyes, 287 + shift, 140, 26, 26);
        Pen mouth(state.tone < 0 ? Color(255, 244, 163, 122) : Color(255, 133, 235, 211), 6);
        if (state.tone > 0)
        {
            graphics.DrawArc(&mouth, 195, 210, 90, 45, 0, 180);
        }
        else if (state.tone < 0)
        {
            graphics.DrawArc(&mouth, 195, 235, 90, 45, 180, 180);
            graphics.DrawLine(&mouth, 160, 123, 194, 137);
            graphics.DrawLine(&mouth, 286, 137, 320, 123);
        }
        else
        {
            graphics.DrawLine(&mouth, 195, 240, 285, 240);
        }
    }

    if (decision.action == "alibi" || decision.action == "refuse")
    {
        SolidBrush blind(Color(255, 34, 37, 43)), edge(Color(255, 60, 64, 73));
        graphics.FillRectangle(&blind, 0, 0, 480, 360);
        for (int y = 0; y < 360; y += 24)
        {
            graphics.FillRectangle(&edge, 0, y, 480, 3);
        }
        FontFamily family(L"Segoe UI");
        Font label(&family, 28, FontStyleBold, UnitPixel);
        SolidBrush ink(Color::White);
        StringFormat centered;
        centered.SetAlignment(StringAlignmentCenter);
        centered.SetLineAlignment(StringAlignmentCenter);
        graphics.DrawString(L"NOTHING TO SEE", -1, &label, RectF(0, 0, 480, 360), &centered, &ink);
    }
    graphics.Flush();
    auto previewPath = JoinPath(root_, L"image-previews-v1.ini");
    auto previews = ParseFields(ReadFile(previewPath, 131072));
    auto fullHash = ImageHash(canvas, false);
    previews[fullHash] = state.picture.empty() ? "default" : state.picture;
    while (previews.size() > 256)
    {
        auto entry = previews.begin();
        if (entry->first == fullHash)
        {
            ++entry;
        }
        previews.erase(entry);
    }
    std::string stored;
    for (const auto& entry : previews)
    {
        stored += entry.first + "=" + entry.second + "\n";
    }
    WriteAtomic(previewPath, stored);
    return PadPng(EncodePng(canvas));
}

std::string StoryEngine::Snapshot(const std::string& kind, const std::string& caller, const std::string& role,
                                  bool qualified)
{
    std::lock_guard<std::mutex> guard(visitsMutex_);
    StoryLock lock(mutex_);
    auto state = LoadState();
    auto personality = ReadPersonalityToken(root_);
    auto identity = state.behavior.epoch + ":" + std::to_string(state.generation) + ":" + personality;
    if (identity != observedState_)
    {
        receipts_.clear();
        observedState_ = identity;
    }
    auto key = kind + ":" + role + ":" + caller;
    auto now = GetTickCount64();
    auto previous = receipts_.find(key);
    if (qualified && previous != receipts_.end() && now - previous->second.accessed < 2000)
    {
        previous->second.accessed = now;
        return previous->second.bytes;
    }
    auto decision = BehaviorEngine::Describe(state.behavior, role);
    if (qualified)
    {
        decision = BehaviorEngine::Visit(state.behavior, kind, role, state.tone);
        ++state.visits[kind];
        ++state.revision;
        state.last = kind;
        AddHistory(state.history, "opened " + kind + (role == "inspector" ? " as inspector" : ""));
        SaveState(state);
    }
    else
    {
        BehaviorState ordinary;
        ordinary.epoch = state.behavior.epoch;
        decision = BehaviorEngine::Describe(ordinary);
    }
    std::string reply, speech;
    bool generated = qualified && role != "inspector" &&
                     ReadPersonalityReply(root_, personality, state.generation, decision.key, reply, speech);
    auto commentary = generated ? reply : decision.line;
    auto count = state.visits[kind];
    std::string bytes;
    if (kind == "image")
    {
        if (decision.action == "cover")
        {
            state.picture.clear();
        }
        bytes = RenderPicture(state, count, decision);
    }
    else if (kind == "audio" || kind == "video")
    {
        auto edited = kind == "audio" ? state.audio : state.video;
        if (kind == "audio" && decision.action == "refuse")
        {
            bytes = PadView(ReadFile(JoinPath(assets_, L"silence.wav")), kind);
        }
        else if (!edited.empty() && decision.action != "cover")
        {
            bytes = PadView(ReadFile(JoinPath(root_, ToWide(edited))), kind);
        }
        else if (kind == "audio" && generated && !speech.empty())
        {
            try
            {
                bytes = PadView(ReadFile(JoinPath(root_, ToWide(speech))), kind);
            }
            catch (...)
            {
            }
        }
        if (bytes.empty())
        {
            unsigned variant = decision.action == "cover" ? 0 : (unsigned)(count % 4);
            bytes = PadView(ReadFile(JoinPath(assets_, ToWide("story-" + std::to_string(variant) +
                                                              (kind == "audio" ? ".wav" : ".mp4")))),
                            kind);
        }
    }
    else if (kind == "source")
    {
        std::string claim = decision.action == "alibi"    ? "THERE WAS NO PICTURE."
                            : decision.action == "cover"  ? "NOTHING UNUSUAL HAS OCCURRED."
                            : decision.action == "refuse" ? "CONTENTS WITHHELD."
                                                          : "THE FILE LIED TO YOU.";
        auto message = SourceLiteral(generated ? reply : claim);
        bytes = PadView("#include <stdio.h>\nint main(void){puts(" + message + ");return 0;}\n", kind);
    }
    else
    {
        std::string text;
        if (decision.action == "refuse")
        {
            text = decision.claim + "\r\n\r\n[REDACTED] [REDACTED] [REDACTED]\r\n";
        }
        else if (decision.action == "cover" || decision.action == "alibi")
        {
            text = decision.claim + "\r\n";
        }
        else
        {
            text = state.message.empty() ? "I'm a perfectly normal file.\r\n" : state.message + "\r\n";
        }
        text += "\r\n" + commentary + "\r\n";
        if (qualified && role != "inspector")
        {
            state.textReply = commentary;
            state.textView = NormalizeText(text);
            SaveState(state);
        }
        bytes = PadView(std::move(text), kind);
    }
    if (qualified)
    {
        if (receipts_.size() >= 64)
        {
            receipts_.erase(receipts_.begin());
        }
        receipts_[key] = {now, bytes};
    }
    return bytes;
}

std::string StoryEngine::DetectFormat(const std::string& bytes)
{
    if (bytes.size() >= 8 && bytes.compare(0, 8, "\x89PNG\r\n\x1a\n", 8) == 0)
    {
        return "image";
    }
    if (bytes.size() > 3 && (unsigned char)bytes[0] == 255 && (unsigned char)bytes[1] == 216)
    {
        return "image";
    }
    if (bytes.size() >= 6 &&
        (bytes.substr(0, 2) == "BM" || bytes.substr(0, 6) == "GIF87a" || bytes.substr(0, 6) == "GIF89a" ||
         bytes.compare(0, 4, "II\x2a\0", 4) == 0 || bytes.compare(0, 4, "MM\0\x2a", 4) == 0))
    {
        return "image";
    }
    if (bytes.size() >= 12 && bytes.substr(0, 4) == "RIFF" && bytes.substr(8, 4) == "WAVE")
    {
        return "audio";
    }
    if (bytes.size() >= 12 && bytes.substr(4, 4) == "ftyp")
    {
        return "video";
    }
    return "text";
}

void StoryEngine::ApplyEdit(const std::string& requested, const std::string& bytes)
{
    if (bytes.size() > MaxEdit)
    {
        throw std::runtime_error("Edit exceeds 32 MiB.");
    }
    auto archive = JoinPath(root_, L"edits");
    RejectReparsePoints(archive);
    if (!CreateDirectoryW(archive.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS)
    {
        throw std::runtime_error("Cannot preserve the saved edit.");
    }
    auto name = ToUtf8(L"edits\\edit-" + NewId() + L".bin");
    WriteAtomic(JoinPath(root_, ToWide(name)), bytes);
    auto kind = requested == "auto" ? DetectFormat(bytes) : requested;
    if (kind == "source")
    {
        kind = "text";
    }
    if (!ValidKind(kind))
    {
        throw std::runtime_error("Unknown edit profile; original preserved in Saved Edits.");
    }
    std::string message;
    if (kind == "text")
    {
        message = bytes;
        if (message.size() >= 2 && (unsigned char)message[0] == 255 && (unsigned char)message[1] == 254)
        {
            if (message.size() % 2)
            {
                throw std::runtime_error("Invalid UTF-16 edit.");
            }
            std::wstring w;
            for (size_t i = 2; i < message.size(); i += 2)
            {
                w += (wchar_t)((unsigned char)message[i] | ((unsigned char)message[i + 1] << 8));
            }
            message = ToUtf8(w);
        }
        if (message.rfind("\xef\xbb\xbf", 0) == 0)
        {
            message.erase(0, 3);
        }
        while (!message.empty() && (message.back() == ' ' || message.back() == '\0' ||
                                    message.back() == '\r' || message.back() == '\n'))
        {
            message.pop_back();
        }
        if (message.size() > 8192)
        {
            throw std::runtime_error("Keep the edited dialogue under 4096 UTF-8 bytes; original preserved.");
        }
        ToWide(message);
    }
    else if (kind == "image")
    {
        IStream* stream = SHCreateMemStream((const BYTE*)bytes.data(), (UINT)bytes.size());
        if (!stream)
        {
            throw std::runtime_error("Unable to inspect saved image.");
        }
        std::unique_ptr<Gdiplus::Image> image(Gdiplus::Image::FromStream(stream));
        bool valid = image && image->GetLastStatus() == Gdiplus::Ok && image->GetWidth() <= 4096 &&
                     image->GetHeight() <= 4096;
        image.reset();
        stream->Release();
        if (!valid)
        {
            throw std::runtime_error("Unsupported or oversized image; original preserved.");
        }
    }
    else
    {
        if (DetectFormat(bytes) != kind)
        {
            throw std::runtime_error("Expected WAV audio or MP4 video; original preserved.");
        }
        PadView(bytes, kind);
    }
    StoryLock lock(mutex_);
    auto state = LoadState();
    if (kind == "image")
    {
        name = ExtractCanvas(root_, bytes, name);
    }
    int courtesy = 0;
    if (kind == "text")
    {
        message = NormalizeText(message);
        if (!state.textView.empty() && message == NormalizeText(state.textView))
        {
            return;
        }
        auto suffix = "\n\n" + state.textReply;
        if (!state.textReply.empty() && message.size() >= suffix.size() &&
            message.compare(message.size() - suffix.size(), suffix.size(), suffix) == 0)
        {
            message = NormalizeText(message.substr(0, message.size() - suffix.size()));
        }
        if (message == NormalizeText(state.message) && state.pendingPicture.empty())
        {
            return;
        }
        if (message.size() > 4096)
        {
            throw std::runtime_error("Keep the edited dialogue under 4096 UTF-8 bytes; original preserved.");
        }
        auto lower = message;
        std::transform(lower.begin(), lower.end(), lower.begin(),
                       [](unsigned char character) { return (char)tolower(character); });
        bool friendly = HasWord(lower, "thank") || HasWord(lower, "thanks") || HasWord(lower, "please") ||
                        HasWord(lower, "sorry") || HasWord(lower, "hello") || HasWord(lower, "nice");
        bool rude = HasWord(lower, "hate") || HasWord(lower, "stupid") || HasWord(lower, "idiot") ||
                    HasWord(lower, "shut up") || HasWord(lower, "go away");
        courtesy = rude ? -1 : friendly ? 1 : 0;
        state.tone = (std::max)(-3, (std::min)(3, state.tone + courtesy * 2));
        state.submitted = message;
        AddHistory(state.history, "user: " + message);
    }
    else if (kind == "image" && name == state.picture)
    {
        return;
    }
    auto outcome = BehaviorEngine::Edited(state.behavior, kind, state.tone, courtesy);
    state.editKind = kind;
    if (kind == "text")
    {
        if (outcome != "reject")
        {
            state.message = outcome == "alter" ? RewriteText(message) : message;
        }
        if (courtesy > 0 && !state.pendingPicture.empty())
        {
            state.picture = state.pendingPicture;
            state.pendingPicture.clear();
            BehaviorEngine::Repaired(state.behavior);
            outcome = "restored picture";
        }
    }
    else if (kind == "image")
    {
        if (outcome == "keep")
        {
            state.picture = name;
            state.pendingPicture.clear();
        }
        else
        {
            state.pendingPicture = name;
            if (outcome == "alter")
            {
                state.picture = TurnPicture(root_, name, state.behavior.action == "mirror");
            }
        }
    }
    else if (kind == "audio")
    {
        state.audio = name;
    }
    else
    {
        state.video = name;
    }
    AddHistory(state.history, kind + " edit: " + outcome);
    state.last = "saved-" + kind;
    ++state.revision;
    ++state.generation;
    SaveState(state);
}

void StoryEngine::Reset()
{
    {
        StoryLock lock(mutex_);
        auto previous = LoadState();
        State state;
        state.generation = previous.generation + 1;
        state.behavior.epoch = ToUtf8(NewId());
        SaveState(state);
    }
    std::lock_guard<std::mutex> guard(visitsMutex_);
    receipts_.clear();
}

std::string StoryEngine::GetStatus()
{
    StoryLock lock(mutex_);
    auto state = LoadState();
    return "revision=" + std::to_string(state.revision) + "\nlast=" + state.last +
           "\nmessage=" + state.message + "\nbehavior=" + state.behavior.action + "\n";
}
