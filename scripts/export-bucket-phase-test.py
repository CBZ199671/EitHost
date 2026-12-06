"""Export Stage 9c electrical standards and bracket means for EitHost's bucket phase test."""

import argparse
import json
from pathlib import Path

import numpy as np


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def retained(matrix):
    return matrix[:, 2:15].reshape(208)


def rms(values):
    return float(np.linalg.norm(values) / np.sqrt(values.size))


def signed_axis(values):
    if not np.isfinite(values).all() or np.any(values.real == 0):
        raise ValueError("Missing signed in-phase voltage in the resistive standard")
    return np.rad2deg(np.angle(values * np.sign(values.real)))


def settings(run):
    if run["channels_one_based"] != list(range(1, 17)):
        raise ValueError("Expected the Stage 9c 16-channel acquisition order")
    return {
        "frequencyHz": run["frequency_calculated_not_measured_hz"],
        "sampleRateHz": run["sample_rate_requested_hz"],
        "pga": run["pga_requested"],
        "range": "Bipolar5V",  # Fixed by the Stage 9c acquisition program.
        "channelCycles": run["excitation_settings"]["ChannelCycles"],
    }


def standard(folder, result):
    hz = result["nominal_frequency_hz"]
    runs = folder.parent.parent / "runs"
    base_run = result["reference_run"]
    run = read_json(runs / base_run / "run.json")
    with np.load(folder / f"R_amplitude_merged_{hz}.npz") as a:
        angles = signed_axis(retained(a["normal_mean"]))
    correction = np.exp(-1j * np.deg2rad(angles))
    with np.load(folder / f"PCB_R_AFTER_{hz}_01_blocks.npz") as a:
        after = retained(a["voltage256"].mean(axis=0))
    with np.load(folder / f"{base_run}_blocks.npz") as a:
        reference = retained(a["voltage256"][a["fit_mask"]].mean(axis=0))
    # Compare in a fixed, signed REAL unit per channel. Dividing by a complex
    # baseline here would cancel any common reference/target phase adjustment.
    with np.load(folder / f"RC_{hz}_holdout_mean_delta.npz") as a:
        predicted = a["original_theory_ratio"] - 1
        measured = (
            (a["original_ratio"] - 1)
            * reference
            / (np.sign(reference.real) * np.abs(reference))
        )
    adjusted = measured * correction
    return {
        "settings": settings(run),
        "offsetDegrees": angles.tolist(),
        "resistiveBeforeRmsDeg": rms(signed_axis(after)),
        "resistiveAfterRmsDeg": rms(signed_axis(after * correction)),
        "rcBeforeError": rms(measured - predicted) / rms(predicted),
        "rcAfterError": rms(adjusted - predicted) / rms(predicted),
        "rcImaginaryCosine": float(
            np.dot(adjusted.imag, predicted.imag)
            / (np.linalg.norm(adjusted.imag) * np.linalg.norm(predicted.imag))
        ),
    }


def mean_window(arrays, prefix):
    values = arrays[f"{prefix}_voltage208"]
    times = arrays[f"{prefix}_unix_seconds"]
    if (
        values.shape != (len(times), 208)
        or not len(times)
        or not np.isfinite(values).all()
        or not np.isfinite(times).all()
        or not np.all(np.diff(times) > 0)
    ):
        raise ValueError(f"Invalid stage {prefix}")
    mean = values.mean(axis=0)
    return {
        "unixSeconds": float(times.mean()),
        "blocks": len(times),
        "real": mean.real.tolist(),
        "imaginary": mean.imag.tolist(),
    }


def brackets(folder):
    report = read_json(folder / "results.json")
    if not (report["input_checks_passed"] and report["eligible_reference_bracket"]):
        raise ValueError(f"Bracket quality or timing check failed: {folder}")
    material = {"acrylic": "亚克力柱", "copper": "裸铜管"}[report["material"]]
    review_file = folder / "reference_recovery_review.json"
    note = ""
    if review_file.exists() and not read_json(review_file).get(
        "accepted_for_parameter_freeze", False
    ):
        note = "取出目标后的空水参考恢复待核。"
    with np.load(folder / "input_arrays.npz") as a:
        for f in report["frequencies"]:
            hz = f["frequency_hz"]
            runs = [r for r in report["runs"] if r["frequency_hz"] == hz]
            configs = [
                settings(
                    read_json(folder.parent.parent / "runs" / r["name"] / "run.json")
                )
                for r in runs
            ]
            if len(configs) != 3 or configs.count(configs[0]) != 3:
                raise ValueError(f"Incompatible bracket settings: {folder}/{hz}")
            yield {
                "label": f"{material} {report['group']}",
                "source": str(folder),
                "settings": configs[0],
                "note": note,
                **{
                    stage.lower(): mean_window(a, f"{hz}_{stage}")
                    for stage in ("BEFORE", "TARGET", "AFTER")
                },
            }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pcb", required=True, type=Path)
    parser.add_argument("--water", type=Path, action="append", default=[])
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    folder = args.pcb.resolve()
    pcb = read_json(folder / "results.json")
    data = {
        "schema": "eithost-bucket-phase-v1",
        "standardSource": f"纯电阻 PCB / R91 并联 10 nF · {folder}",
        "standards": [standard(folder, f) for f in pcb["frequencies"]],
        "brackets": [b for water in args.water for b in brackets(water.resolve())],
    }
    content = json.dumps(
        data, ensure_ascii=False, allow_nan=False, separators=(",", ":")
    )
    with args.output.open("x", encoding="utf-8") as output:
        output.write(content)


if __name__ == "__main__":
    main()
