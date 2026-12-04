cmake_minimum_required(VERSION 3.20)
project(JAF VERSION 0.1.0 LANGUAGES CXX)

if(NOT WIN32 OR NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "JAF requires Windows and an MSVC x64 generator.")
endif()

set(WINFSP_ROOT "" CACHE PATH "WinFsp installation with Core and Developer components")
foreach(required "inc/winfsp/winfsp.h" "lib/winfsp-x64.lib" "bin/winfsp-x64.dll")
    if(NOT EXISTS "${WINFSP_ROOT}/${required}")
        message(FATAL_ERROR "Missing ${WINFSP_ROOT}/${required}. Install WinFsp Core and Developer.")
    endif()
endforeach()

add_executable(JafFs
    src/FileSystem/FileSystem.cpp
    src/FileSystem/StoryEngine.cpp
    src/FileSystem/BehaviorEngine.cpp
    src/FileSystem/MountManager.cpp
)
target_compile_features(JafFs PRIVATE cxx_std_17)
target_compile_options(JafFs PRIVATE /utf-8)
target_compile_definitions(JafFs PRIVATE UNICODE _UNICODE NOMINMAX)
target_include_directories(JafFs PRIVATE "${WINFSP_ROOT}/inc")
target_link_libraries(JafFs PRIVATE
    "${WINFSP_ROOT}/lib/winfsp-x64.lib"
    advapi32 shell32 ole32 uuid shlwapi gdiplus delayimp
)
target_link_options(JafFs PRIVATE "/DELAYLOAD:winfsp-x64.dll")
set_target_properties(JafFs PROPERTIES
    MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>"
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/build/app"
    RUNTIME_OUTPUT_DIRECTORY_RELEASE "${CMAKE_SOURCE_DIR}/build/app"
    RUNTIME_OUTPUT_DIRECTORY_DEBUG "${CMAKE_SOURCE_DIR}/build/app"
)
add_custom_command(TARGET JafFs POST_BUILD
    COMMAND "${CMAKE_COMMAND}" -E copy_if_different
        "${WINFSP_ROOT}/bin/winfsp-x64.dll" "$<TARGET_FILE_DIR:JafFs>"
    COMMAND "${CMAKE_COMMAND}" -E copy_directory
        "${CMAKE_SOURCE_DIR}/assets" "$<TARGET_FILE_DIR:JafFs>/assets"
    VERBATIM
)
