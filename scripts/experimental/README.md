# Windows scene-depth experiment

Fetch the model files through `scripts/models/fetch.sh`, including the scene-depth models described at the top of that script. Use a Windows x64 CPython 3.12 installation and install the pinned wheel dependencies into a separate directory with `python -m pip install --target <packages> -r scripts/experimental/requirements.txt`.

```powershell
./scripts/experimental/publish-depth-preview.ps1 -OutputDirectory <empty-folder> -Python <python.exe> -PythonPackages <packages>
```

Start `current/composa.exe` in the output folder. Open a photo and choose **Filter → Distance Fog**. A rectangular selection can guide the subject mask. Use **Analyze again** on a saved effect to recreate its depth coverage. The sky receives more haze toward the horizon, and exterior halo repair checks depth on the outward side of the subject.
