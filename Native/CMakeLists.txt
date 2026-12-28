cmake_minimum_required(VERSION 3.22)
project(StageTourOpusDecoder LANGUAGES C)

if(NOT WIN32 OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "The Opus decoder targets Windows x64.")
endif()

set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
set(CMAKE_SUPPRESS_REGENERATION ON)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "Build static Xiph libraries")
set(BUILD_TESTING OFF)
set(OPUS_BUILD_PROGRAMS OFF)
set(OPUS_BUILD_TESTING OFF)
set(OPUS_BUILD_SHARED_LIBRARY OFF)
set(OPUS_STATIC_RUNTIME ON CACHE BOOL "Link the MSVC runtime statically")
set(XIPH_SOURCES "" CACHE PATH "Directory containing the verified Xiph source releases")

add_subdirectory("${XIPH_SOURCES}/libogg-1.3.6" ogg EXCLUDE_FROM_ALL)
add_subdirectory("${XIPH_SOURCES}/opus-1.6.1" opus EXCLUDE_FROM_ALL)
if(CMAKE_C_COMPILER_ID STREQUAL "MSVC")
    # Keep Xiph's hardened assertions while removing the checkout path from __FILE__.
    file(TO_NATIVE_PATH "${XIPH_SOURCES}/opus-1.6.1" OPUS_SOURCE_PREFIX)
    target_compile_options(opus PRIVATE "/d1trimfile:${OPUS_SOURCE_PREFIX}")
endif()

set(OPUSFILE_SOURCE "${XIPH_SOURCES}/opusfile-0.12")
add_library(StageTourOpusDecoder SHARED
    OpusDecoder.c
    Mp3Decoder.c
    "${OPUSFILE_SOURCE}/src/info.c"
    "${OPUSFILE_SOURCE}/src/internal.c"
    "${OPUSFILE_SOURCE}/src/opusfile.c"
    "${OPUSFILE_SOURCE}/src/stream.c"
)
target_include_directories(StageTourOpusDecoder PRIVATE "${XIPH_SOURCES}" "${OPUSFILE_SOURCE}/include")
target_link_libraries(StageTourOpusDecoder PRIVATE Opus::opus Ogg::ogg)
target_compile_definitions(StageTourOpusDecoder PRIVATE _CRT_SECURE_NO_WARNINGS)
if(CMAKE_C_COMPILER_ID STREQUAL "MSVC")
    target_link_options(StageTourOpusDecoder PRIVATE /DEBUG:NONE)
endif()
