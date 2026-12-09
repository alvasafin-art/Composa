// SPDX-License-Identifier: GPL-3.0-or-later
#include "moge/Moge.h"
#include "nn/vk/Context.h"

#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace fs = std::filesystem;

namespace {
void analyze(const fs::path& checkpoint, const fs::path& input, const fs::path& output)
{
    std::ifstream source(input, std::ios::binary);
    int32_t dimensions[2];
    if (!source.read(reinterpret_cast<char*>(dimensions), sizeof(dimensions)))
        throw std::runtime_error("Could not read the image dimensions.");
    const auto [width, height] = dimensions;
    if (width < 14 || height < 14 || width > 1024 || height > 1024)
        throw std::runtime_error("Unexpected MoGe-3 input dimensions.");
    const size_t pixels = static_cast<size_t>(width) * height;
    std::vector<uint8_t> planar(pixels * 3);
    if (!source.read(reinterpret_cast<char*>(planar.data()), planar.size()) || source.peek() != std::char_traits<char>::eof())
        throw std::runtime_error("Unexpected MoGe-3 input length.");

    std::vector<float> rgb(pixels * 3);
    for (size_t i = 0; i < pixels; ++i)
        for (size_t channel = 0; channel < 3; ++channel)
            rgb[i * 3 + channel] = planar[channel * pixels + i] / 255.0f;

    moge::Predictor model;
    model.load(checkpoint.u8string());
    moge::PredictOptions options;
    options.num_tokens = 3600;
    options.refine_steps = 3;
    options.want_mask = true;
    const auto result = model.predict(rgb.data(), width, height, options);
    const float focal = result.focal * static_cast<float>(std::hypot(width, height)) / 2.0f;
    if (result.depth.size() != pixels || result.mask.size() != pixels || result.normal.size() != pixels * 3 ||
        !std::isfinite(focal) || focal <= 0)
        throw std::runtime_error("The Vulkan runner returned invalid geometry.");

    std::vector<float> valid(pixels);
    for (size_t i = 0; i < pixels; ++i)
        valid[i] = result.mask[i] > 0.5f && std::isfinite(result.depth[i]) && result.depth[i] > 0 ? 1.0f : 0.0f;

    std::ofstream destination(output, std::ios::binary);
    const auto write = [&](const float* values, size_t count) {
        destination.write(reinterpret_cast<const char*>(values), count * sizeof(float));
    };
    write(&focal, 1);
    write(result.depth.data(), pixels);
    write(result.normal.data(), pixels * 3);
    write(valid.data(), pixels);
    destination.close();
    if (!destination)
        throw std::runtime_error("Could not write the Vulkan depth map.");
}

int run(const std::vector<fs::path>& args)
{
    try
    {
        if (args.size() == 2 && args[1] == "--probe")
        {
            nn::vk::Context::get();
            std::cout << "composa-moge-vulkan/1\n";
            return 0;
        }
        if (args.size() != 4)
            throw std::runtime_error("Usage: composa-moge-vulkan checkpoint.pt source.rgb depth.bin");
        analyze(args[1], args[2], args[3]);
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
}

int wmain(int argc, wchar_t** argv)
{
    return run(std::vector<fs::path>(argv, argv + argc));
}
