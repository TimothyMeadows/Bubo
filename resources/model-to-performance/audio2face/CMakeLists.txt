cmake_minimum_required(VERSION 3.22)
project(bubo_audio2face LANGUAGES CXX)

set(BUBO_AUDIO2FACE_SDK_ROOT "" CACHE PATH "Root of the separately built pinned NVIDIA audio2x SDK output")
find_path(AUDIO2X_INCLUDE audio2face/audio2face.h PATHS "${BUBO_AUDIO2FACE_SDK_ROOT}/include" NO_DEFAULT_PATH REQUIRED)
find_library(AUDIO2X_LIBRARY NAMES audio2x PATHS "${BUBO_AUDIO2FACE_SDK_ROOT}/lib" NO_DEFAULT_PATH REQUIRED)

add_executable(bubo-audio2face worker.cpp)
target_compile_features(bubo-audio2face PRIVATE cxx_std_20)
target_include_directories(bubo-audio2face PRIVATE "${AUDIO2X_INCLUDE}")
target_link_libraries(bubo-audio2face PRIVATE "${AUDIO2X_LIBRARY}")

if(UNIX)
    # Match the pinned SDK and look for exact installed dependencies beside the worker.
    target_compile_definitions(bubo-audio2face PRIVATE _GLIBCXX_USE_CXX11_ABI=0)
    set_target_properties(bubo-audio2face PROPERTIES BUILD_WITH_INSTALL_RPATH TRUE INSTALL_RPATH "$ORIGIN")
elseif(MSVC)
    set_property(TARGET bubo-audio2face PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreadedDLL")
endif()
