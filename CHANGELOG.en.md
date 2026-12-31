# Changelog

Language: [繁體中文](CHANGELOG.md) · [English](CHANGELOG.en.md) · [日本語](CHANGELOG.ja.md)

This file records changes already made to the code and documentation. It is written as engineering notes and does not describe planned items as completed.

The entries below start on 2026-12-23 and are listed from newest to oldest. Dates are in Taiwan time (UTC+8). The current product version is still 0.1.0.0, and all of these entries are development changes under that version. The short codes at the end of each entry are the corresponding commits.

## 2026-12-31

### Added

- Defect image synthesis tool: local Ollama vision advice, SD 1.5 inpainting with LoRA, review window, and import/export of kept synthetic NG images for thread damage and rust. Models and venv live in `D:\Models\DefectSynth`. See `docs/DEFECT_SYNTH.md`.

## 2026-12-30

### Added

- Flow templates: six built-in templates, plus saving, importing, exporting, renaming, duplicating, and deleting custom templates. A template can be selected when creating a project. Applying a template first creates a restorable backup of the existing flow and parameters, keeps images and annotations, and preserves existing classes by default. Templates cannot be applied while a long-running operation is in progress. (`b929ced`, `dac1431`)
- Auto-labeling documentation, a built-in local help page, and screenshots made with synthetic images. The README, auto-labeling guide, and auto-labeling overview are available in Traditional Chinese, English, and Japanese. (`ba246dd`, `d85f7cd`, `576f4eb`)
- The VZ_STUDIO_HOME environment variable, which overrides the application's data root directory. (`fd80f68`)
- Verification scripts for the RTX 2080 Ti that run multiple build, DLL, and CUDA checks together. (`9846967`, `3dfaf74`)
- CPU stress testing for concurrent multi-model inference with FlowCli stress: specify multiple .vzmodel files or projects with their own image folders, run them in one process or in separate processes, and choose auto, cpushare, or a fixed thread count. It outputs a CSV of per-inference timings, latency statistics, counts of inferences exceeding 150 ms and 1000 ms, memory and CPU usage, and compares concurrent inspection results with those from running each model alone. The tests recorded in the commit were 3-minute runs using small synthetic models. (`4480e71`)
- scripts/cpu_stress_2080ti.ps1: runs from any git worktree and tests auto, cpushare, and a fixed 4 threads in sequence. Each configuration and process mode runs for 35 minutes by default, and segments can be run separately. Source projects are read-only; results and a Traditional Chinese REPORT.md are written to the output folder. (`4480e71`)
- A "Development" section before the license section in all three README languages, describing that the code is written by AI, the author's role, the development tools, the models used, and billing usage. (`74eb713`)

### Changed

- The operation manual in the Help menu and the user manual on the welcome page now open the built-in help page. If the file is missing, the app shows a message and writes to studio.log. (`8216b6d`)
- FlowCli bench now uses automatic thread allocation, like the SDK, when --threads is not specified. (`73ec06b`)
- SAM interactive labeling now uses CUDA 12.8 in a separate VzAiStudio.SamWorker process by default. If the worker cannot start or no GPU is available, it falls back to the CPU in the main process. (`eda228b`, `f1cf44c`)
- Unified reading of sam.json: both the nested vzsam format and the older flat format are accepted, and nested fields take priority. (`aec6211`, `6e8f74c`)
- Solution builds now give priority to copying the newly built VzAiStudio.Native.dll in the repository to the application, FlowCli, and test outputs, preventing use of an outdated native DLL. (`117852f`, `6e8f74c`)
- Automatic CPU thread allocation can take into account the total number of CPU models running on the machine through the VZ_CPU_SHARE_MODELS environment variable, allowing separate processes to share cores. When unset, only models in the current process are counted. (`4480e71`)
- FlowCli now uses Server GC and forces garbage collection after warm-up to reduce tail latency during concurrent multi-model inference. (`4480e71`)

### Fixed

- EfficientAD now fails explicitly and writes a Traditional Chinese log message when teacher weights are missing. (`a762f5a`)
- Tests no longer delete models in the actual user directory: tests now use a separate temporary directory, and recursive deletion of the actual %LOCALAPPDATA%\VzAiStudio directory and its models directory is refused. (`fd80f68`)
- Pinned LibTorch CUDA DLL lookup to its own directory to avoid mixing CUDA runtimes with SAM. CUBLAS_WORKSPACE_CONFIG is now set before CUDA initialization so that both C# and native code can read it. Fixed a 0xC0000409 error caused by releasing the DETR cache when the process exits. (`fd80f68`, `2c1672b`)
- The SDK's list of instances after dynamic cropping now matches the workstation; regions smaller than the minimum area are no longer listed as extra instances. (`1f320b7`)
- The DETR self-test now preloads the LibTorch CUDA runtime when CUDA is specified and moves non-parameter attributes such as positional embeddings to the model's device. (`5d74938`)
- Improved the stability of the segmentation post-processing performance test, class-weight training test, and gallery cache test. (`0276b47`, `dd09508`, `6da345e`)

## 2026-12-29

### Added

- studio.log now records full exception details and rotates automatically when it exceeds 5 MB. Added quick context menus to the gallery and flow blocks. (`a0471b8`)
- A shared progress panel at the bottom of the main window shows the current task, percentage, counts, elapsed time, and estimated remaining time, with a Stop button. (`ad85ae9`)
- Segmentation labeling now has four brush size presets (5, 25, 50, and 100 px), accepts directly entered sizes, and remembers the last size used. Added an inline color palette and a button to clear annotations. (`183239c`, `e9fd891`, `98347e1`)
- A "locate target" role for flow nodes: segmentation results used to find individual objects are no longer treated as defects. The node role can be set from the context menu to automatic, find defects, or locate target. (`8e8a040`)
- Overall judgment can aggregate results for multiple instances in the same original image: apply conditions to the whole image, mark the image NG if any instance has a defect, or apply conditions to each instance. (`553efbc`)
- Each node can restrict its images by image tag, filename prefix, gallery selection, or data split. Added conversion for older two-stage projects. (`b8363d5`)
- Released the source code under AGPL-3.0 and added copyright notices, third-party notices, a linking exception, and ignore rules to prevent committing on-site images, datasets, weights, and keys. (`9da802b`, `f6c9b7a`)
- Unsupervised segmentation and classification can use PatchCore or EfficientAD anomaly detection, which can be trained on good images only. (`295e115`, `7252e1b`)
- SAM interactive labeling: create mask drafts from positive points, negative points, or boxes, then correct them before accepting them as annotations. Compatible GPUs use ONNX Runtime CUDA; the feature uses the CPU on failure or when no GPU is available. (`9d309de`, `9c74e34`, `1bb0879`)
- Import of YOLO-seg, COCO, and mask folders through vz-dataset.json, recording sources and licenses. Non-commercial, paid, or unclearly licensed data can be used only in evaluation/experiment mode, and models trained on it cannot be exported as production models. Segmentation and classification can be fine-tuned starting from an existing model. (`cf9a2a7`)
- A toggleable live log panel in the main window, showing epoch and batch progress for training and batch inference. (`1696daf`, `718bce6`)
- A thumbnail view for the gallery, an on-demand thumbnail cache, and quick image switching with the Up and Down arrow keys. (`f5a6b33`)
- Annotation exchange with X-AnyLabeling / ISAT, including masks with holes. Before importing, the app creates a backup, shows change statistics, and asks for confirmation if there are conflicts. (`62f17d9`)
- YOLO11 object detection and instance segmentation, and RT-DETR-R18 and D-FINE-N object detection, with LibTorch inference and fine-tuning and tools for converting weights. (`606ea62`, `8c730ad`)
- Segmentation training supports per-class loss weights, set manually or calculated by median frequency or inverse square root. Loss options include weighted cross-entropy, Focal, Dice, and combinations of these. (`73d6ace`)
- The headless FlowCli command-line tool: export-flow exports an entire flow, compare compares workstation and SDK results, and bench measures inference time. (`3ef0ec7`)
- Windows setup and build scripts for installing .NET 10, Visual Studio Build Tools, and CPU LibTorch and building the project on cloud machines or machines without a GPU. The native CPU build script can now run in PowerShell 5.1. (`a652fdc`)
- RTX 2080 Ti acceptance scripts in tools/acceptance. (`3ae989f`)
- The SDK can choose the segmentation decision method (argmax or class probability threshold), control whether raw JSON from each stage is retained, and specify the native DLL and LibTorch directories when opening a model. (`10b4a23`)
- Stage-by-stage warm-up when opening a model or loading a project, and optional bucketed padding. FlowCli bench outputs a CSV of individual inferences and tail-latency statistics. (`8f807f1`, `0a022a2`, `7465cb5`, `804b607`)

### Changed

- The flow bar now stays at the top of the main window. Clicking a node switches the workspace below it, and clicking the node again returns to the labeling view. (`2e4ece9`, `e0c56ac`, `782626d`)
- Training, inference, evaluation, model export, auto-labeling, and other long-running operations now run in the background, and most can be stopped midway. (`ad85ae9`, `e0c56ac`, `782626d`)
- Segmentation annotations and annotations in other modules are saved automatically after editing. The app asks for confirmation about saving before closing the main window, switching projects, or returning to the welcome page. (`5af8a7c`, `782626d`)
- The default color for defect annotations is now green. (`98347e1`)
- Model export now packages the entire flow into a single .vzmodel file. A single call to VzModelSession.Run in the SDK returns the judgment, instance boxes, and defect boxes. Added dynamic cropping based on upstream results. Older single-module packages can still be loaded. (`1c5c4a1`)
- Downstream segmentation labels, trains, runs inference, and evaluates per original image and view ID, and directly lists the instances dynamically cropped from upstream results. (`e9cc846`)
- Reduced memory allocations and repeated grayscale computations during CPU inference. When multiple CPU models run concurrently, threads are allocated according to the number of physical cores and models, without a global lock across models. (`3978910`, `ef78742`)
- The workstation and SDK now share the same image decoding code, and 8-bit BMP files use their palettes. (`c291a25`)
- Disabled cuDNN benchmark and TorchScript profiling by default to reduce the time of the first inference on a new image size. Set VZ_CUDNN_BENCHMARK=1 to re-enable cuDNN benchmark. (`8f807f1`)
- Revised wording in comments and user-facing documentation, and made some user documents bilingual in Chinese and English. (`6d0105f`)

### Removed

- The export window's previous dropdown for exporting a single module and its option to export a module folder. (`1c5c4a1`)

### Fixed

- Switching projects no longer overwrites the new project's flow with the previous project's flow. Fixed a crash when opening overall judgment, a view converter binding error, and accidental segmentation brush input. (`ca2f2d9`)
- Opening the training parameters or inference parameters tab no longer starts evaluation automatically. The progress panel returns to the ready state after inference or evaluation. (`f971403`)
- Improved the readability of vertical step labels in the segmentation workspace. Training and inference parameters are now saved when switching flow nodes. (`cadbd5a`)
- Fixed the fallback path for geometric matching, reducing the center error of position alignment. (`81988cb`)
- Fixed missing gradients in the encoder classification head during RT-DETR / D-FINE fine-tuning and a hard-coded class count during conversion. Fixed BatchNorm remaining in training mode after YOLO11 and RT-DETR / D-FINE training. (`fe9a1b8`, `17a99e9`, `20034e8`)
- Fixed a PatchCore compilation failure with MSVC and CPU thread settings not taking effect immediately. Defect scores in older packages are now the mean probability of the region, consistent with newer packages. (`c9cc978`, `10b4a23`)
- Moved SAM's CUDA 12.8 DLLs to a separate sam-cuda subfolder and fixed incorrect CUDA version detection. LibTorch and SAM now share the same cuDNN 9 installation within one process. (`d610ae5`, `c9ac281`, `2e10638`)
- Fixed a thread-ownership failure when running overall judgment on the UI thread for BMP images loaded in the background. (`166f201`)
- The embedded segmentation training tab now displays a Traditional Chinese message when YOLO11 weights are missing. (`ceb371e`)
- JSON output no longer fails on infinite or NaN values. --device cpu is no longer overridden by project settings. The workstation side of FlowCli compare now lists detections from all stages. (`2175ff0`, `0f98250`, `5c7f0bc`)
- After loading, RT-DETR now moves its parameters, buffers, and positional embeddings together to the model's device. (`682a1b1`)
- Fixed path handling in the DETR self-test on Windows and improved the checks for YOLO11 BatchNorm and class-weighted training. (`84ddc82`, `39f04ae`, `d2dca8e`)
- Corrected the end node of the flow in the manifest example in the project format documentation. (`35ee999`)

## 2026-12-28

### Added

- A transparent annotation brush, Labelme export, data export, rendered result export, filtering of annotations by attributes and range, and JPEG image reading. (`83b1d71`)
- Connected-component post-processing and filtering, EMA best weights, edge-snapping annotation, high-resolution overlapping tiles, Lab color preprocessing for rust, defect copy-paste augmentation, losses for small defects, DRAEM unsupervised segmentation, threshold scanning with feedback of misclassified samples, and model version comparison. (`83b1d71`)
- Three speed presets for object detection, inference speed estimation before training, automatic parameter search, ROI templates for multiple product types, production-line score drift monitoring with false-positive and false-negative feedback, and a reparameterizable backbone. (`83b1d71`)
- An original vector icon toolbar for the segmentation labeling workspace. (`98cb2c1`)
- Segmentation inference acceleration: CUDA FP16, GPU pre- and post-processing, batched tiles, fast judgment, and a half-width backbone. Added an adjustable Cosine Annealing learning rate schedule and exposed these settings in the UI. (`da53561`, `7cddc0a`)
- Production-line .vzmodel packaging and VzAiStudio.Runtime for .NET Framework 4.7.2 (x64) and .NET 10, supporting concurrent CPU inference with multiple models. Production lines can adjust thresholds and nested AND/OR judgment rules. (`7c1f16b`)
- An on-premises LAN auto-labeling gateway and pre-labeling for a single image, a specified range, or a random sample. The annotation canvas gained layer controls, an image information card, crosshairs with pixel readouts, and zoom up to 40x. (`7c1f16b`)
- The eight main AI modules gained fine-tuning from pretrained weights, best-checkpoint saving, data splitting, sample judgment, and confusion matrices. Added pretrained model management, batch import and export of Mask PNG / YOLO / COCO annotations, and headless end-to-end tests. (`b5cbab6`)

### Changed

- The segmentation labeling workspace is now embedded in the single main window. (`98cb2c1`)
- Single-channel grayscale images remain single-channel throughout the flow, and files and strings consistently use UTF-8. (`7c1f16b`)
- Segmentation post-processing now reuses memory buffers to reduce processing time. (`8a902a1`)

### Fixed

- Fixed distortion when reading BMP images whose width is not a multiple of 4, and a possible error when unloading the native DLL on Windows. (`7c1f16b`)
- Skipped NaN scores in localization and detection heatmaps and prevented invalid values in JSON output. Fixed a test that did not restore global hardware settings. (`b5cbab6`, `8a902a1`)

## 2026-12-27

### Fixed

- Distinguished the apply smart annotation and save buttons, and completed tool names and selection highlighting. Fixed the missing prompt about changed view geometry when opening the first image. (`3b9d257`)
- Fixed OCR no-learning regions disappearing after reopening, the OCR editing tool being unable to change text, incorrect display of rotated localization boxes after reopening, and invalid SdkSample --json output. Model export now excludes inference caches. (`3b9d257`)

## 2026-12-24

### Added

- A welcome page and project entry dialog for creating and opening projects and accessing recent projects and workspaces. The default project directory is Projects next to the executable, falling back to the local user directory if it is not writable. Added a mascot and application icon. (`e5f6525`)

### Changed

- Menus now use a dark style. Nodes on the flow canvas can be dragged to negative coordinates. View converters are displayed as pairs with their downstream AI modules, and the segmentation canvas can select views already applied upstream. (`e5f6525`)

### Fixed

- Fixed canvas backgrounds covering images and annotations. When view geometry changes or mask sizes do not match, the app now offers choices instead of automatically deleting annotations. (`e5f6525`)

## 2026-12-23

### Added

- The main VzAiStudio Windows workstation: workspace and project management, image import and deduplication, version management, and gallery filtering, sorting, tags, and context menus. (`b9efc2c`, `5e8544c`, `24c03b5`)
- Flow nodes and a flow canvas with undo and redo. View converters support drawing boxes, filtering, masking, and automatic splitting. (`97e20d3`, `6f7334b`)
- Segmentation labeling tools (brush, line, fill, magic wand, eraser, and smart annotation), emphasis and no-learning regions, and segmentation training, inference, thresholds, evaluation, and training curves. Training and inference can run on the CPU when no GPU is available. (`ed83f3e`, `ce105ea`)
- Object detection, classification, localization, geometric matching, assembly inspection, OCR, unsupervised segmentation, and unsupervised classification, along with data splitting, resumed training, and interactive score distribution charts. (`dc22b2a`, `adb4e0b`, `2be3ad5`)
- A condition interface for overall judgment, C# scripts, a function library, and graphical editing. Also added tools for region calculation, image preprocessing, blob analysis, measurement, code reading, camera calibration, and custom regions. (`f874266`, `ccd0d3e`)
- A vision-language model candidate box workspace that connects to OpenAI-compatible endpoints and provides dual-track inference, filtering, evaluation, and fine-tuning of a lightweight local model. (`45909f6`)
- Factory mode, HTML / CSV reports, data packages, Labelme / LabelImg import, model export, a training queue, one-click inference, and hardware selection. Added a C# SDK for secondary development, samples, and CPU-only deployment instructions. (`ceaed6c`, `3fb34a2`)

### Fixed

- Fixed an incorrect reference order in the dark theme styles that prevented the main window from opening. (`e1df49a`)
- Fixed native build and runtime issues with LibTorch 2.9.1 on Windows, detection box clamping, the classification self-test, and native handling of UTF-8 Windows paths. (`2d45d38`, `9290334`, `384f6ab`, `4162978`)

## 0.1.0.0

The product version is set to 0.1.0.0. `Version`, `AssemblyVersion`, `FileVersion`, and `InformationalVersion` are configured centrally in `Directory.Build.props` at the repository root. Individual csproj files no longer specify their own versions. `VzAiStudio.Runtime` still builds for both `net472` and `net10.0`; its TargetFramework settings are unchanged.

The workstation title bar and About screen read the version from the assembly and display "VzAiStudio 0.1.0.0". The same version is written to `studio.log` at startup.

The native `VzAiStudio.Native.dll` previously had no version resource. This update adds a Windows version resource, also reading its numbers from `Directory.Build.props`. `vz_get_api_version` remains the C ABI version and is separate from the product version. The `formatVersion` fields of `.vzmodel` files and project files remain format versions and have not been changed to the product version.

This version of the workstation includes the following auto-labeling features.

- A locally trained segmentation model can generate mask drafts.
- Local "Auto pixel labeling" can generate mask drafts without a model.
- A LAN gateway can receive images. The host currently runs only "Auto pixel labeling" and does not relay images to the cloud.
- Free and paid pre-labeling through OpenRouter are connected. The vision model returns only boxes. If SAM weights are available, the boxes prompt SAM to generate masks; otherwise, "Auto pixel labeling" runs inside the boxes.
- Drafts are written as annotations only after a person clicks "接受草稿" (Accept draft).
- Segmentation pre-labeling with local Ollama is not yet available.

For known limitations, see [`OVERVIEW.en.md`](OVERVIEW.en.md) and [`docs/AUTO_LABELING.en.md`](docs/AUTO_LABELING.en.md). Fine-tuning a vision-language model with reviewed annotations, and performing local inspection or assisted judgment, are still planned and have not been implemented.

Public documentation now uses descriptive names: SAM-related labeling is called "SAM interactive labeling", and the candidate box workspace is called "vision-language model candidate boxes". Button text in the UI was not changed in this update.
