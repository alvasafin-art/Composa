# Local object selection

In Composa, open **AI Settings → Models**. Install MagicTouch V2 INT8 and BiRefNet V1 Lite Matting. Install BiRefNet V2 Lite DIS5K to use **Refine openings**. Click **Install local selection runtime** to create a separate Python 3.12 environment in Composa's AI storage. The installer uses the Python 3.12 launcher on Windows or `python3.12` on the PATH on Linux. On Linux, the runtime also needs the system EGL and OpenGL libraries (libegl1, libgles2 and libgl1 on Debian and Ubuntu). The editor uses the installed Python packages and hash-checked local weights after setup.

To reuse an existing compatible runtime, set `COMPOSA_SELECTION_PYTHON` to its Python executable before starting Composa. For a CUDA environment, run `python scripts/selection/setup.py <AI-storage>/selection-runtime --torch-index https://download.pytorch.org/whl/cu130`. MagicTouch inference runs on the CPU. BiRefNet V1 can use CUDA if local selection GPU acceleration is enabled.

The object tool offers **Normal**, **Hair and fur**, and **Fine details and text**. The separate **Refine openings** command takes the current selection, applies the raw V2 alpha in its interior and commits one undoable edit. The dialog for refining a selection and the MCP command use the same V1 backend. The depth range mask uses MagicTouch for a selected subject's box and V1 for constrained alpha. Background replacement locates its temporary subject with MagicTouch and checks the result against the original alpha.

The BiRefNet V1 Python implementation in `birefnet_v1` is from the [author checkpoint at 99c3341](https://huggingface.co/ZhengPeng7/BiRefNet_lite-matting/tree/99c3341) under MIT. [Model notices](../../packaging/THIRD-PARTY-NOTICES.txt)
