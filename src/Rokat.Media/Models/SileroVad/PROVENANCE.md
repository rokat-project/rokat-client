# Silero VAD — local microphone speech classification

- Authors: Silero Team.
- Project: https://github.com/snakers4/silero-vad
- Version: `v6.2`.
- Pinned commit: `be95df9152c0d7618fa1edfeb296fc3dae32376f`.
- License: [MIT](LICENSE.txt).
- Original
  model: https://raw.githubusercontent.com/snakers4/silero-vad/be95df9152c0d7618fa1edfeb296fc3dae32376f/src/silero_vad/data/silero_vad.onnx
- SHA-256: `1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3`.
- The original ONNX asset is retained without conversion, quantization or retraining.

The model runs on the client through the existing ONNX Runtime dependency. It
classifies microphone speech during the local echo check and controls live
microphone transmission when smart speech activation is enabled. Push-to-talk
bypasses speech activation. The model is never downloaded at runtime; inference
and recurrent state stay on the client. Live microphone audio is sent through
the configured self-hosted media server according to the transmission settings;
the model does not require an external account or inference service. Its
recurrent state and 32 ms input window are bounded and discarded with the local
audio session.

The streaming adapter follows the pinned upstream `OnnxWrapper` in
`src/silero_vad/utils_vad.py`: 512 samples at 16 kHz plus 64 samples of previous
context, recurrent `state` of shape `[2, 1, 128]`, scalar `sr=16000`, and outputs
`output` and `stateN`. Like the upstream wrapper, 48 kHz input is decimated by
three, with phase retained between capture blocks. A new stream resets context
and state. Detection uses probability hysteresis (0.6 to enter, 0.35 to leave).

VAD identifies speech activity; it does not recognize words, identify a speaker,
or guarantee rejection of music containing vocals or speech from a loudspeaker.
