# Optional MoGe 3 Vulkan runner

This helper runs MoGe 3 FP16 through Spirula Studio's native geometry API. It returns float depth and normals, a validity mask and the focal length recovered from the image. It uses 3600 tokens and three refinement passes, including on images smaller than the network's token grid.

Build on Windows in a Visual Studio developer shell using the prerequisites in [Spirula Studio's build guide](https://github.com/harry7557558/spirula-studio/blob/v2026.11.27/docs/build.md). Clone that exact tag into a separate directory. Run these commands from the Composa checkout.

    git -C C:/src/spirula-studio apply /absolute/path/to/Composa/scripts/moge-vulkan/exact-tokens.patch
    cmake -S scripts/moge-vulkan -B vulkan-build -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_TRY_COMPILE_CONFIGURATION=Release -DSPIRULA_SOURCE=C:/src/spirula-studio
    cmake --build vulkan-build --target composa-moge-vulkan
    vulkan-build/composa-moge-vulkan.exe --probe

In Composa, select the executable under **Settings → Performance → Use Vulkan runner…**, then choose **Vulkan** for MoGe 3. Install the CPU runtime if prompted. It prepares a cached copy of the same FP16 weights for the helper. Spirula Studio's Vulkan library performs inference. The helper is distributed separately under GPL‑3.0 or later with Spirula Studio and its corresponding source.
