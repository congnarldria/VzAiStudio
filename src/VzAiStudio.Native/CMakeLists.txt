cmake_minimum_required(VERSION 3.16)
project(VzAiStudioNative LANGUAGES CXX)

# 純 C++17。絕對不要啟用 CUDA 語言、不要編譯任何 .cu 檔。
# 本機 nvcc 可能是 11.2，而 CUDA 版 LibTorch 是 cu126；只要連結預先建好的 torch_cuda 即可使用 GPU。
# 無顯卡電腦可改用 CPU-only LibTorch，同一顆 VzAiStudio.Native.dll 仍須編得過。
# 第 14 階段：CPU 是一等公民。沒有 NVIDIA 顯卡或沒有 nvcuda.dll 也必須能啟動。
# 建置腳本見 scripts/build-native-cpu.ps1；說明見 docs/CPU_ONLY_GUIDE.md。
# 絕對不要新增第二顆原生 DLL，也不要啟用 CUDA 語言或編譯 .cu。
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

# 產品版號只讀倉庫根目錄的 Directory.Build.props，與受控組件同一來源。
set(_vz_props "${CMAKE_CURRENT_SOURCE_DIR}/../../Directory.Build.props")
if(NOT EXISTS "${_vz_props}")
  message(FATAL_ERROR "找不到 Directory.Build.props，無法設定 VzAiStudio.Native 版號。")
endif()
file(READ "${_vz_props}" _vz_props_text)
if(NOT _vz_props_text MATCHES "<Version>([0-9]+)\\.([0-9]+)\\.([0-9]+)\\.([0-9]+)</Version>")
  message(FATAL_ERROR "Directory.Build.props 的 Version 必須是四段數字，例如 0.1.0.0。")
endif()
set(VZ_VERSION_MAJOR "${CMAKE_MATCH_1}")
set(VZ_VERSION_MINOR "${CMAKE_MATCH_2}")
set(VZ_VERSION_PATCH "${CMAKE_MATCH_3}")
set(VZ_VERSION_BUILD "${CMAKE_MATCH_4}")
set(VZ_PRODUCT_VERSION "${VZ_VERSION_MAJOR}.${VZ_VERSION_MINOR}.${VZ_VERSION_PATCH}.${VZ_VERSION_BUILD}")
message(STATUS "VzAiStudio.Native 產品版號：${VZ_PRODUCT_VERSION}")

option(VZ_WITH_LIBTORCH "若找得到 LibTorch 則連結；找不到時仍建置誠實 stub" ON)

if(NOT DEFINED VZ_LIBTORCH_DIR OR VZ_LIBTORCH_DIR STREQUAL "")
  if(DEFINED ENV{VZ_LIBTORCH_DIR} AND NOT "$ENV{VZ_LIBTORCH_DIR}" STREQUAL "")
    set(VZ_LIBTORCH_DIR "$ENV{VZ_LIBTORCH_DIR}")
  elseif(WIN32 AND EXISTS "D:/third_party/libtorch/include")
    set(VZ_LIBTORCH_DIR "D:/third_party/libtorch")
  endif()
endif()

set(VZ_LIBTORCH_FOUND FALSE)
set(VZ_TORCH_MANUAL FALSE)
set(VZ_LIBTORCH_HAS_CUDA 0)

function(vz_detect_libtorch_cuda lib_dir)
  set(has_cuda 0 PARENT_SCOPE)
  if(NOT lib_dir)
    return()
  endif()
  if(WIN32)
    if(EXISTS "${lib_dir}/torch_cuda.lib" AND EXISTS "${lib_dir}/c10_cuda.lib")
      set(has_cuda 1 PARENT_SCOPE)
    endif()
  else()
    if((EXISTS "${lib_dir}/libtorch_cuda.so" OR EXISTS "${lib_dir}/libtorch_cuda.dylib") AND
       (EXISTS "${lib_dir}/libc10_cuda.so" OR EXISTS "${lib_dir}/libc10_cuda.dylib"))
      set(has_cuda 1 PARENT_SCOPE)
    endif()
  endif()
endfunction()

if(VZ_WITH_LIBTORCH)
  if(VZ_LIBTORCH_DIR)
    list(APPEND CMAKE_PREFIX_PATH "${VZ_LIBTORCH_DIR}")
  endif()

  # Windows 上 TorchConfig.cmake 會呼叫 enable_language(CUDA)，遇到本機舊版 nvcc（如 11.2 vs cu126）
  # 會直接 FATAL_ERROR 而不會回到 fallback。所以在 Windows 上直接走手動匯入純 C++ include 與 .lib！
  option(VZ_USE_FIND_PACKAGE_TORCH "是否呼叫 find_package(Torch)（Windows 預設 OFF 以避開 nvcc 版本衝突）" OFF)
  if(NOT WIN32 OR VZ_USE_FIND_PACKAGE_TORCH)
    find_package(Torch QUIET)
  endif()
  if(Torch_FOUND)
    set(VZ_LIBTORCH_FOUND TRUE)
    message(STATUS "VzAiStudio.Native：已透過 find_package(Torch) 找到 LibTorch")
  elseif(VZ_LIBTORCH_DIR AND EXISTS "${VZ_LIBTORCH_DIR}/include/torch/csrc/api/include/torch/torch.h")
    set(_vz_lib_dir "${VZ_LIBTORCH_DIR}/lib")
    if(WIN32)
      if(EXISTS "${_vz_lib_dir}/torch.lib" AND EXISTS "${_vz_lib_dir}/torch_cpu.lib" AND EXISTS "${_vz_lib_dir}/c10.lib")
        set(VZ_LIBTORCH_FOUND TRUE)
        set(VZ_TORCH_MANUAL TRUE)
        message(STATUS "VzAiStudio.Native：find_package(Torch) 失敗，改用 Windows 手動匯入 LibTorch（不呼叫 nvcc）")
      endif()
    else()
      if(EXISTS "${_vz_lib_dir}/libtorch.so" OR EXISTS "${_vz_lib_dir}/libtorch.dylib")
        set(VZ_LIBTORCH_FOUND TRUE)
        set(VZ_TORCH_MANUAL TRUE)
        message(STATUS "VzAiStudio.Native：find_package(Torch) 失敗，改用手動匯入 LibTorch")
      endif()
    endif()
  endif()

  if(VZ_LIBTORCH_FOUND)
    if(VZ_LIBTORCH_DIR)
      vz_detect_libtorch_cuda("${VZ_LIBTORCH_DIR}/lib")
      set(VZ_LIBTORCH_HAS_CUDA ${has_cuda})
    endif()
    if(VZ_LIBTORCH_HAS_CUDA)
      message(STATUS "VzAiStudio.Native：偵測到 CUDA 版 LibTorch（torch_cuda／c10_cuda）")
    else()
      message(STATUS "VzAiStudio.Native：CPU-only LibTorch 或未找到 CUDA 函式庫，將以 CPU 路徑建置")
    endif()
  endif()
endif()

set(_vz_native_sources
  src/vz_json.cpp
  src/vz_native_api.cpp
  src/vz_geom_match.cpp
  src/vz_cpu_share.cpp
  src/vz_infer_diag.cpp
)
if(WIN32)
  enable_language(RC)
  configure_file(
    "${CMAKE_CURRENT_SOURCE_DIR}/vz_native_version.rc.in"
    "${CMAKE_CURRENT_BINARY_DIR}/vz_native_version.rc"
    @ONLY)
  list(APPEND _vz_native_sources "${CMAKE_CURRENT_BINARY_DIR}/vz_native_version.rc")
endif()

add_library(VzAiStudio.Native SHARED ${_vz_native_sources})

target_include_directories(VzAiStudio.Native
  PUBLIC
    ${CMAKE_CURRENT_SOURCE_DIR}/include
  PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/src
)

target_compile_definitions(VzAiStudio.Native PRIVATE VZ_NATIVE_EXPORTS)

if(MSVC)
  target_compile_options(VzAiStudio.Native PRIVATE /utf-8 /EHsc /W3 /wd4251 /wd4275 /wd4244 /wd4267)
  target_compile_definitions(VzAiStudio.Native PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN _CRT_SECURE_NO_WARNINGS)
else()
  target_compile_options(VzAiStudio.Native PRIVATE -Wall -Wextra -Wno-unused-parameter)
endif()

set_target_properties(VzAiStudio.Native PROPERTIES
  OUTPUT_NAME "VzAiStudio.Native"
  PREFIX ""
  WINDOWS_EXPORT_ALL_SYMBOLS OFF
)

if(VZ_LIBTORCH_FOUND)
  target_sources(VzAiStudio.Native PRIVATE
    src/vz_seg_torch.cpp
    src/vz_torch_runtime.cpp
    src/vz_det_torch.cpp
    src/vz_detr_torch.cpp
    src/vz_detr_seg_torch.cpp
    src/vz_cls_torch.cpp
    src/vz_loc_torch.cpp
    src/vz_ocr_torch.cpp
    src/vz_unsuper_seg_torch.cpp
    src/vz_unsuper_cls_torch.cpp
    src/vz_patchcore_torch.cpp
    src/vz_efficientad_torch.cpp
    src/vz_vlm_torch.cpp
    src/vz_yolo_torch.cpp
    src/vz_jit_device.cpp
    src/vz_model_cache.cpp
  )
  target_compile_definitions(VzAiStudio.Native PRIVATE VZ_WITH_LIBTORCH=1)
  target_compile_definitions(VzAiStudio.Native PRIVATE VZ_LIBTORCH_HAS_CUDA=${VZ_LIBTORCH_HAS_CUDA})

  if(VZ_TORCH_MANUAL)
    target_include_directories(VzAiStudio.Native PRIVATE
      "${VZ_LIBTORCH_DIR}/include"
      "${VZ_LIBTORCH_DIR}/include/torch/csrc/api/include"
    )
    if(WIN32)
      set(_vz_libs
        "${VZ_LIBTORCH_DIR}/lib/torch.lib"
        "${VZ_LIBTORCH_DIR}/lib/torch_cpu.lib"
        "${VZ_LIBTORCH_DIR}/lib/c10.lib"
      )
      if(VZ_LIBTORCH_HAS_CUDA)
        list(APPEND _vz_libs
          "${VZ_LIBTORCH_DIR}/lib/torch_cuda.lib"
          "${VZ_LIBTORCH_DIR}/lib/c10_cuda.lib"
        )
      endif()
      target_link_libraries(VzAiStudio.Native PRIVATE ${_vz_libs})
      target_link_directories(VzAiStudio.Native PRIVATE "${VZ_LIBTORCH_DIR}/lib")
    else()
      find_library(VZ_LIB_TORCH torch PATHS "${VZ_LIBTORCH_DIR}/lib" NO_DEFAULT_PATH)
      find_library(VZ_LIB_TORCH_CPU torch_cpu PATHS "${VZ_LIBTORCH_DIR}/lib" NO_DEFAULT_PATH)
      find_library(VZ_LIB_C10 c10 PATHS "${VZ_LIBTORCH_DIR}/lib" NO_DEFAULT_PATH)
      target_link_libraries(VzAiStudio.Native PRIVATE ${VZ_LIB_TORCH} ${VZ_LIB_TORCH_CPU} ${VZ_LIB_C10})
      if(VZ_LIBTORCH_HAS_CUDA)
        find_library(VZ_LIB_TORCH_CUDA torch_cuda PATHS "${VZ_LIBTORCH_DIR}/lib" NO_DEFAULT_PATH)
        find_library(VZ_LIB_C10_CUDA c10_cuda PATHS "${VZ_LIBTORCH_DIR}/lib" NO_DEFAULT_PATH)
        target_link_libraries(VzAiStudio.Native PRIVATE ${VZ_LIB_TORCH_CUDA} ${VZ_LIB_C10_CUDA})
      endif()
    endif()
  else()
    target_link_libraries(VzAiStudio.Native PRIVATE ${TORCH_LIBRARIES})
  endif()

  if(MSVC)
    # LibTorch 官方 Windows 套件使用 /MD。
    set_property(TARGET VzAiStudio.Native PROPERTY MSVC_RUNTIME_LIBRARY "MultiThreadedDLL")
    if(VZ_LIBTORCH_HAS_CUDA)
      # 延遲載入 CUDA 相依 DLL，降低無 NVIDIA 驅動電腦在行程啟動期直接崩潰的機會。
      # 無顯卡部署仍建議改用 CPU-only LibTorch 套件。
      target_link_options(VzAiStudio.Native PRIVATE
        "/DELAYLOAD:torch_cuda.dll"
        "/DELAYLOAD:c10_cuda.dll")
      target_link_libraries(VzAiStudio.Native PRIVATE delayimp)
    endif()
  endif()
else()
  target_sources(VzAiStudio.Native PRIVATE src/vz_seg_stub.cpp)
  message(STATUS "VzAiStudio.Native：未找到 LibTorch，建置誠實 stub（hasLibTorch=false）")
endif()

if(UNIX AND NOT APPLE)
  target_link_libraries(VzAiStudio.Native PRIVATE ${CMAKE_DL_LIBS})
  find_package(OpenMP)
  if(OpenMP_CXX_FOUND)
    # Linux 測試建置連結 OpenMP，讓 stub 也能驗證每條執行緒各自的 omp_set_num_threads。
    target_link_libraries(VzAiStudio.Native PRIVATE OpenMP::OpenMP_CXX)
  endif()
endif()

add_executable(vz_detr_self_test src/vz_detr_self_test_main.cpp)
target_include_directories(vz_detr_self_test PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/include)
target_link_libraries(vz_detr_self_test PRIVATE VzAiStudio.Native)
if(UNIX AND NOT APPLE)
  set_target_properties(vz_detr_self_test PROPERTIES BUILD_RPATH "$ORIGIN")
endif()
