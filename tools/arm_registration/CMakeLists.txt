cmake_minimum_required(VERSION 3.20)
project(AkvrArmRegistration LANGUAGES C CXX)

add_subdirectory("${CMAKE_CURRENT_SOURCE_DIR}/../../../references/minhook" minhook)
add_library(AkvrArmRegistration SHARED observer.cpp)
target_compile_features(AkvrArmRegistration PRIVATE cxx_std_17)
target_link_libraries(AkvrArmRegistration PRIVATE minhook)
set_target_properties(AkvrArmRegistration PROPERTIES SUFFIX ".asi")
