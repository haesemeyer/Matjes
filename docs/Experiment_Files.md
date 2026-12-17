# Experiment files

Each experiment started in the Experiment step (UI step 5) creates its own folder in the chosen destination:

```
<destination>/<yyyyMMdd_HHmmss>_<experiment name>/
    experiment.json          what was entered, the volume scan, file layout, counts, settings snapshot
    piezo_readback.f32       piezo position monitor during the whole run (raw float32, volts)
    volumes/
        volumes_0000.tif     kept planes, uint16, one frame per page
        volumes_0001.tif     ...files are split at whole volumes (RecordingMaxFileMegabytes)
        frames.tsv           one line per page: camera frame, volume, plane, camera time, status
```

`experiment.json` is written when the experiment starts and rewritten when it ends, so a crash still leaves a record.
`run.outcome` says how the run ended (`completed`, `stopped by user`, `stopped: writing failed (...)`, ...).

## Volumes

Only the kept planes of each volume are saved (frames on the linear part of the piezo sawtooth, chosen in the
volume scan step), so a saved volume has fewer planes than the scan's frames per volume. Pages are in recording order:

```
page = volume * planes_per_volume + plane      (plane 0 = first kept plane)
```

This is the interleaved layout Suite2P expects. Point `data_path` at the `volumes` folder and set `nplanes`, `nchannels`
and `fs` from the `suite2p` block of `experiment.json` (in `ops` for older Suite2P versions, split between `db` and
`settings` in newer ones):

```python
import json
meta = json.load(open("experiment.json"))
s2p = meta["suite2p"]   # data_path ("volumes"), nplanes, nchannels (1), fs, Ly, Lx
```

(`fs` is the volume rate, i.e. the sampling rate of each plane.) Suite2P converts uint16 TIFFs to int16 by halving the values.

### Blank pages

If a frame is lost (overwritten in the camera's buffer) or dropped (the disk did not keep up and the write buffer,
`RecordingBufferMegabytes`, was full), a blank page is written in its place so that every later page keeps its plane.
These frames are marked `lost` or `dropped` in `frames.tsv` and counted in `experiment.json` under `counts`.
Missed camera triggers (`camera_missed_triggers_estimate`) are different: the camera never took the frame, so the plane
assignment of all later frames shifts. Any non-zero count there means the data need checking.

## Piezo read-back

`piezo_readback.f32` holds one float32 per read-back sample (volts; multiply by `um_per_volt` for microns), at
`sample_rate_hz`. Camera frame `f` (counted from the scan start, as `frame_number` in `frames.tsv`) spans samples
`f * samples_per_frame` to `(f + 1) * samples_per_frame`. Lost samples are NaN.

```python
import numpy as np
rb = np.fromfile("piezo_readback.f32", dtype="<f4") * meta["files"]["piezo_readback"]["um_per_volt"]
```

## Not saved yet

Laser power, stimulus and tail (behavior) data are `null` in `experiment.json` until that hardware is connected.
