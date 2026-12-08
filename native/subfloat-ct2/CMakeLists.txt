# Matches the pinned CTranslate2 v4.9.2, which needs 3.24.
cmake_minimum_required(VERSION 3.24)

# Use the static MSVC runtime in every subproject so the DLL needs no redistributable.
set(CMAKE_POLICY_DEFAULT_CMP0091 NEW)
set(CMAKE_POLICY_DEFAULT_CMP0077 NEW)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded")

project(subfloat_ct2 LANGUAGES C CXX)

set(SUBFLOAT_CT2_SOURCE_DIR "" CACHE PATH "CTranslate2 source tree at the pinned tag")
set(SUBFLOAT_SPM_SOURCE_DIR "" CACHE PATH "SentencePiece source tree at the pinned tag")
set(SUBFLOAT_DNNL_SOURCE_DIR "" CACHE PATH "oneDNN source tree at the pinned tag")
if(NOT EXISTS "${SUBFLOAT_CT2_SOURCE_DIR}/CMakeLists.txt" OR NOT EXISTS "${SUBFLOAT_SPM_SOURCE_DIR}/CMakeLists.txt"
   OR NOT EXISTS "${SUBFLOAT_DNNL_SOURCE_DIR}/CMakeLists.txt")
  message(FATAL_ERROR "Set SUBFLOAT_CT2_SOURCE_DIR, SUBFLOAT_SPM_SOURCE_DIR and SUBFLOAT_DNNL_SOURCE_DIR (see build.sh).")
endif()

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "" FORCE)
endif()

# Cache entry: CTranslate2 unsets the normal variable after configuring Ruy.
set(CMAKE_POSITION_INDEPENDENT_CODE ON CACHE BOOL "" FORCE)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)

# oneDNN: static, GEMM-only inference build on the THREADPOOL CPU runtime. patches/ctranslate2-dnnl-threadpool.patch
# hands it CTranslate2's own per-replica thread pool (intra_threads), so the library needs no OpenMP/TBB DLL and no
# thread ever spin-waits. ITT/VTune hooks stay out of the binary.
set(DNNL_LIBRARY_TYPE "STATIC" CACHE STRING "" FORCE)
set(DNNL_CPU_RUNTIME "THREADPOOL" CACHE STRING "" FORCE)
set(DNNL_GPU_RUNTIME "NONE" CACHE STRING "" FORCE)
set(DNNL_ENABLE_WORKLOAD "INFERENCE" CACHE STRING "" FORCE)
set(DNNL_ENABLE_PRIMITIVE "CONVOLUTION;REORDER" CACHE STRING "" FORCE)
set(DNNL_ENABLE_JIT_PROFILING OFF CACHE BOOL "" FORCE)
set(DNNL_ENABLE_ITT_TASKS OFF CACHE BOOL "" FORCE)
set(DNNL_BUILD_EXAMPLES OFF CACHE BOOL "" FORCE)
set(DNNL_BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(ONEDNN_BUILD_GRAPH OFF CACHE BOOL "" FORCE)
add_subdirectory("${SUBFLOAT_DNNL_SOURCE_DIR}" onednn EXCLUDE_FROM_ALL)

# CTranslate2 looks oneDNN up with find_path/find_library; pre-seeding the cache points it at the target built above.
set(DNNL_INCLUDE_DIR "${SUBFLOAT_DNNL_SOURCE_DIR}/include" CACHE PATH "" FORCE)
set(DNNL_LIBRARY dnnl CACHE STRING "" FORCE)

# CTranslate2: CPU only, int8 GEMM through the static oneDNN above, no prebuilt MKL/OpenMP runtimes.
set(WITH_MKL OFF CACHE BOOL "" FORCE)
set(WITH_DNNL ON CACHE BOOL "" FORCE)
set(WITH_OPENBLAS OFF CACHE BOOL "" FORCE)
set(WITH_RUY OFF CACHE BOOL "" FORCE)
set(WITH_CUDA OFF CACHE BOOL "" FORCE)
set(OPENMP_RUNTIME "NONE" CACHE STRING "" FORCE)
set(ENABLE_CPU_DISPATCH ON CACHE BOOL "" FORCE)
set(BUILD_CLI OFF CACHE BOOL "" FORCE)
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)
add_subdirectory("${SUBFLOAT_CT2_SOURCE_DIR}" ctranslate2 EXCLUDE_FROM_ALL)

set(SPM_ENABLE_SHARED OFF CACHE BOOL "" FORCE)
set(SPM_ENABLE_TCMALLOC OFF CACHE BOOL "" FORCE)
set(SPM_BUILD_TEST OFF CACHE BOOL "" FORCE)
set(SPM_ENABLE_MSVC_MT_BUILD ON CACHE BOOL "" FORCE)
add_subdirectory("${SUBFLOAT_SPM_SOURCE_DIR}" sentencepiece EXCLUDE_FROM_ALL)

add_library(subfloat_ct2 SHARED src/subfloat_ct2.cpp)
target_compile_features(subfloat_ct2 PRIVATE cxx_std_17)
target_include_directories(subfloat_ct2 PRIVATE include "${SUBFLOAT_SPM_SOURCE_DIR}/src")
target_link_libraries(subfloat_ct2 PRIVATE ctranslate2 sentencepiece-static)
set_target_properties(subfloat_ct2 PROPERTIES
  CXX_VISIBILITY_PRESET hidden
  VISIBILITY_INLINES_HIDDEN ON)

if(UNIX AND NOT APPLE)
  # Export only sf_ct2_*: no C++ runtime or upstream symbol can clash with other native libraries in the process.
  target_link_options(subfloat_ct2 PRIVATE
    -static-libstdc++ -static-libgcc
    -Wl,--exclude-libs,ALL
    -Wl,--no-undefined
    -Wl,--version-script=${CMAKE_CURRENT_SOURCE_DIR}/exports.map)
endif()
