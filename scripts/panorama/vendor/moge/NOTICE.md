# MoGe-3 inference

Source is from [Microsoft MoGe revision 74fbce0](https://github.com/microsoft/MoGe/tree/74fbce054ebed49800de42d0ad0e83495065719a), under the accompanying MIT license. Its DINOv2 modules carry Meta’s Apache 2.0 license in `model/modules/dinov2/LICENSE`.

Composa adapts the runtime to local safetensors, implements sparse inference in PyTorch, and keeps only the geometry utilities used by the model. No component in this directory downloads weights.
