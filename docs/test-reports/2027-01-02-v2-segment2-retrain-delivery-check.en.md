# 2027-01-02 Thread-Damage and Red-Rust v2 Segment-2 Retrain Delivery Check

[繁體中文](2027-01-02-v2-segment2-retrain-delivery-check.md) · [English](2027-01-02-v2-segment2-retrain-delivery-check.en.md) · [日本語](2027-01-02-v2-segment2-retrain-delivery-check.ja.md)

[Back to the test report index](README.en.md)

This document is a **delivery check**, **not a formal evaluation**. The figures are only for checking this retrain output and the attached JSON. They are not a formal acceptance or release basis.

- Date: 2027-01-02 (Taipei time, UTC+8)
- Scope: test-set delivery check after the thread-damage and red-rust v2 segment-2 retrain
- Source: attached `v2retrain_20270102_td_eval_segment-2.json` (thread damage) and `v2retrain_20270102_rr_eval_segment-2.json` (red rust, 12/29 run). Main-run red-rust figures are taken from `eval_segment-2.json` in `rr_main_logs` under `v2retrain_20270102` on the workstation. This report contains only numbers and text.
- Training: the 12/29 run used the 12/29 training tools and parameters, so the result can be compared with v1. Red rust was also retrained once with main-branch code (`fa07760`, including the `portable_shuffle` shuffle fix), with data and parameters unchanged.
- Project: VzAiStudio, developed in-house.

## Conclusion

The delivery check read both segment-2 evaluation JSON files. In both files, `train.count` is 0, `outsideSplitLabeled.count` is 0, and `coreReport` is `null`. The image-level, pixel-level, region-level, and threshold-scan figures below all come from `test`.

**Thread-damage v2 can be delivered.** Test set, 81 images: image-level TP 8, TN 73, FP 0, FN 0, precision 1, recall 1; pixel IoU 0.6075. The v1 comparison is TP 7, FN 1, IoU 0.6586. v2 image-level misses went from 1 to 0, and pixel IoU is lower than v1.

**Red-rust v2 needs the light-rust / heavy-rust decision criteria clarified first.** The 12/29 test set, 89 images, 3 classes: image-level TP 9, TN 59, FP 21, FN 0, precision 0.3, recall 1; pixel precision 0.2496, with high overkill. v1 is 2 classes with different data, so the two cannot be compared directly. Of the 21 overkill images in the 12/29 run, 20 belong to the “pending review (CHECK)” batch, that is, images that v2 relabeled from light rust to OK; only 1 is a true OK image. The main cause of overkill is the light-rust versus heavy-rust decision criteria (annotation definition). After the extra retrain with main-branch code (`fa07760`), image-level FP went from 21 to 20, pixel precision 0.2985, IoU 0.28; overkill remains high.

**Recommend adopting the main-run red-rust model and keeping the 12/29 run as backup; the light-rust / heavy-rust decision criteria still need to be clarified.**

The threshold scan in both JSON files is marked “僅供參考，未套用到工程門檻” (for reference only, not applied to the project threshold). `bestF1Threshold` and `bestF1` are likewise for reference only. The JSON does not provide per-class pixel metrics. Heavy-rust breakdown figures are analysis results (not eval JSON fields): 12/29 run TP 7, FN 1, FP 13, TN 68; main run TP 7, FN 1, FP 12, TN 69.

Limitation: the best epoch was selected on the test set, so test metrics are optimistic; the same applies to v1.

## File-name encoding fix

When the v2 project was copied on 12/29, image file names were encoded incorrectly (UTF-8 was read as CP437), and none of the files could be read. 1,638 file names were restored to the names recorded in the catalog: red rust 903, thread damage 735. Annotations were unaffected. This report does not list individual image file names.

## Common evaluation JSON fields

| Field | Thread damage | Red rust |
| --- | --- | --- |
| `train.count` | 0 | 0 |
| `test.count` | 81 | 89 |
| `outsideSplitLabeled.count` | 0 | 0 |
| `coreReport` | `null` | `null` |
| Region match rule | Any pixel overlap with the other region counts as a hit | Any pixel overlap with the other region counts as a hit |

## Thread-damage v2 test set

Source: `v2retrain_20270102_td_eval_segment-2.json`.

### Image level

| Item | Value |
| --- | --- |
| Count | 81 |
| TP | 8 |
| TN | 73 |
| FP | 0 |
| FN | 0 |
| Precision | 1 |
| Recall | 1 |

### Pixel level

| Item | Value |
| --- | --- |
| Precision | 0.805 |
| Recall | 0.7123 |
| IoU | 0.6075 |
| Dice | 0.7559 |
| Mean IoU per foreground image | 0.5501 |

The JSON does not provide per-class pixel metrics.

### Region level

| Item | Value |
| --- | --- |
| Ground-truth regions | 11 |
| Predicted regions | 11 |
| Detected | 9 |
| Missed | 2 |
| False alarm | 2 |
| Recall | 0.8182 |
| Precision | 0.8182 |

### Threshold scan (for reference only, not applied to the project threshold)

JSON `thresholdScanReference.note`: 僅供參考，未套用到工程門檻 (for reference only, not applied to the project threshold). `bestF1Threshold` 0.95, `bestF1` 1. Scan points run from 0.05 to 0.95 in steps of 0.05, and every point has the same figures.

| Threshold | TP | FP | TN | FN | Precision | Recall | F1 | Miss rate | Overkill rate |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 0.05 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.1 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.15 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.2 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.25 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.3 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.35 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.4 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.45 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.5 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.55 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.6 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.65 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.7 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.75 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.8 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.85 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.9 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |
| 0.95 | 8 | 0 | 73 | 0 | 1 | 1 | 1 | 0 | 0 |

## Red-rust v2 test set

Source: `v2retrain_20270102_rr_eval_segment-2.json`. This round has 3 classes.

### Image level

| Item | Value |
| --- | --- |
| Count | 89 |
| TP | 9 |
| TN | 59 |
| FP | 21 |
| FN | 0 |
| Precision | 0.3 |
| Recall | 1 |

Image-level FP is 21; overkill is high.

### Pixel level

| Item | Value |
| --- | --- |
| Precision | 0.2496 |
| Recall | 0.88 |
| IoU | 0.2413 |
| Dice | 0.3888 |
| Mean IoU per foreground image | 0.8055 |

Pixel precision is 0.2496; overkill is high. The JSON does not provide per-class pixel metrics.

### Heavy-rust breakdown (analysis result)

The figures below are analysis results, not eval JSON fields.

| Item | 12/29 run | main run |
| --- | --- | --- |
| TP | 7 | 7 |
| FN | 1 | 1 |
| FP | 13 | 12 |
| TN | 68 | 69 |

### Region level

| Item | Value |
| --- | --- |
| Ground-truth regions | 20 |
| Predicted regions | 50 |
| Detected | 19 |
| Missed | 1 |
| False alarm | 33 |
| Recall | 0.95 |
| Precision | 0.34 |

### Threshold scan (for reference only, not applied to the project threshold)

JSON `thresholdScanReference.note`: 僅供參考，未套用到工程門檻 (for reference only, not applied to the project threshold). `bestF1Threshold` 0.95, `bestF1` 0.5833333333333334. The highest F1 is at threshold 0.95, where recall falls to 0.7777777777777778 and miss rate rises to 0.2222222222222222. This scan was not applied to the project threshold.

| Threshold | TP | FP | TN | FN | Precision | Recall | F1 | Miss rate | Overkill rate |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 0.05 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.1 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.15 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.2 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.25 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.3 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.35 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.4 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.45 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.5 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.55 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.6 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.65 | 9 | 21 | 59 | 0 | 0.3 | 1 | 0.4615384615384615 | 0 | 0.2625 |
| 0.7 | 9 | 20 | 60 | 0 | 0.3103448275862069 | 1 | 0.4736842105263158 | 0 | 0.25 |
| 0.75 | 9 | 20 | 60 | 0 | 0.3103448275862069 | 1 | 0.4736842105263158 | 0 | 0.25 |
| 0.8 | 9 | 19 | 61 | 0 | 0.32142857142857145 | 1 | 0.4864864864864865 | 0 | 0.2375 |
| 0.85 | 9 | 17 | 63 | 0 | 0.34615384615384615 | 1 | 0.5142857142857142 | 0 | 0.2125 |
| 0.9 | 8 | 16 | 64 | 1 | 0.3333333333333333 | 0.8888888888888888 | 0.48484848484848486 | 0.1111111111111111 | 0.2 |
| 0.95 | 7 | 8 | 72 | 2 | 0.4666666666666667 | 0.7777777777777778 | 0.5833333333333334 | 0.2222222222222222 | 0.1 |

## Extra red-rust retrain with main-branch code

Red rust was retrained once with main-branch code (`fa07760`, including the `portable_shuffle` shuffle fix), with data and parameters unchanged. Main-run figures are taken from `eval_segment-2.json` in `rr_main_logs`. The 12/29 figures come from `v2retrain_20270102_rr_eval_segment-2.json`. The table below is the test comparison.

| Item | main run (`fa07760`) | 12/29 run |
| --- | --- | --- |
| Image-level TP | 9 | 9 |
| Image-level TN | 60 | 59 |
| Image-level FP | 20 | 21 |
| Image-level FN | 0 | 0 |
| Pixel precision | 0.2985 | 0.2496 |
| Pixel recall | 0.8184 | 0.88 |
| Pixel IoU | 0.28 | 0.2413 |
| Pixel Dice | 0.4374 | 0.3888 |
| Region detected (hit) | 18 | 19 |
| Region missed | 2 | 1 |
| Region false alarm | 34 | 33 |
| Best epoch | 77 | Not in the JSON |
| val Dice | 0.437795 | Not in the JSON |

Image-level FP is 20 on the main run and 21 on the 12/29 run. Overkill remains high on both runs.

## Overkill analysis

Of the 21 overkill images in the 12/29 red-rust run, 20 belong to the “pending review (CHECK)” batch, that is, images that v2 relabeled from light rust to OK; only 1 is a true OK image. The main cause of overkill is therefore the light-rust versus heavy-rust decision criteria (annotation definition). This section does not list any file names.

## Comparison with v1

| Item | v1 | v2 this delivery check |
| --- | --- | --- |
| Thread-damage image-level TP | 7 | 8 |
| Thread-damage image-level FN | 1 | 0 |
| Thread-damage pixel IoU | 0.6586 | 0.6075 |
| Red-rust class count | 2 classes | 3 classes |
| Red-rust data | Different from v2 | This test set, 89 images |
| Red-rust image / pixel figures | Cannot be compared directly with this round | TP 9, TN 59, FP 21, FN 0; pixel precision 0.2496 |

For thread-damage v1, only the TP, FN, and IoU above were provided. Red-rust v1 and v2 differ in class count and data, so this report does not place those figures side by side.

## Limitations

- The best epoch was selected on the test set, so test metrics are optimistic; the same applies to v1.
- This document is a delivery check, not a formal evaluation.
- The threshold scan and `bestF1Threshold` are for reference only and were not applied to the project threshold.
- The JSON does not provide per-class pixel metrics. The heavy-rust breakdown is an analysis result, not an eval JSON field.

## Not run or not included

- The 12/29 attached JSON does not provide epoch count, elapsed time, or device information. The main-run `eval_segment-2.json` verification record provides best epoch 77 and val Dice 0.437795. This report does not invent figures that are absent.
- This report does not attach images, weights, or model files, and does not list individual image file names.
