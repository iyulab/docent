# ocr-ko

Two models of PP-OCRv5 by the PaddleOCR team, as ONNX files: one finds the lines on a page, the other reads Korean and English letters. docent did not change the files.

| File | From | Commit | SHA-256 |
|---|---|---|---|
| `det.onnx` | `inference.onnx` of https://huggingface.co/PaddlePaddle/PP-OCRv5_mobile_det_onnx | e6f4fa85f00e168c862bc462aebca69eef9b3d3d | a431985659dc921974177a95adcfbb90fd9e51989a5e04d70d0b75f597b6e61d |
| `rec.onnx` | `languages/korean/rec.onnx` of https://huggingface.co/monkt/paddleocr-onnx | 7b02d0a30a07ba2b92ad1ff5a8941ae2c633de65 | 322f140154c820fcb83c3d24cfe42c9ec70dd1a1834163306a7338136e4f1eaa |
| `dict.txt` | `languages/korean/dict.txt` of https://huggingface.co/monkt/paddleocr-onnx | 7b02d0a30a07ba2b92ad1ff5a8941ae2c633de65 | a88071c68c01707489baa79ebe0405b7beb5cca229f4fc94cc3ef992328802d7 |

- PaddlePaddle published `det.onnx` in this form. `rec.onnx` is its model https://huggingface.co/PaddlePaddle/korean_PP-OCRv5_mobile_rec, converted from the format of PaddlePaddle to ONNX with paddle2onnx by the publisher of monkt/paddleocr-onnx, who says so there.
- License: Apache License 2.0, as stated in the model cards of these repositories. They have no license file and no NOTICE file. The text is in `LICENSE.txt`, beside this file.
- Copyright line of the source repository https://github.com/PaddlePaddle/PaddleOCR, as it stands in its license file: Copyright (c) 2016 PaddlePaddle Authors. All Rights Reserved.
