# DPDFNet2 48 kHz HR — microphone noise suppression

Rokat's microphone processor uses the original **FP32 DPDFNet2 HR**, locally via
ONNX Runtime CPU. No conversion, quantization, training or metadata rewriting is
applied. No account or runtime download is required. The packaged default is a
12 dB attenuation limit; noisy-spectrum mixing retains the upstream four-hop
alignment. Analysis/synthesis adds one hop, for 2400 samples / 50 ms total.

- Publisher: Ceva-IP, [DPDFNet](https://github.com/ceva-ip/DPDFNet).
- Source revision: `9bd9844a227bb6aa57e55588d8d0e961fcff1c46`.
- Official model repository: [Ceva-IP/DPDFNet](https://huggingface.co/Ceva-IP/DPDFNet),
  revision `dd6818d00f50c836fed43a6243ebe49116de5964`.
- [Pinned original model](https://huggingface.co/Ceva-IP/DPDFNet/resolve/dd6818d00f50c836fed43a6243ebe49116de5964/onnx/dpdfnet2_48khz_hr.onnx):
  `dpdfnet2_48khz_hr.onnx`, 10,493,337 bytes,
  SHA-256 `7f0575a5cec0ba4ffd8f8bd657e06d007e4ccdd955d76faab922b9d3291dc14b`.
- Licence: Apache-2.0, retained in [LICENSE.txt](LICENSE.txt). The pinned upstream
  model card declares Apache-2.0 for its ONNX assets.

The model accepts float32 spectra `[1, 1, 481, 2]` and recurrent state `[56436]`.
The adapter retains metadata-derived normalizer seeds, the Vorbis window, hop480
and FFT960. FFT optimization changes the transform implementation, not its size,
window or model weights. Model signatures and SHA-256 are checked at startup.

DPDFNet8 and the FastEnhancer family are comparison assets of Rokat Audio Lab;
they are not copied into the main client's fresh publish output.
