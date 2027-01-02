# The models

The image of the server holds no model. `Dockerfile.model` builds an image of these, and `prepare-model` and `prepare-page-model` download them. The last one is in neither image: `prepare-rerank-model` downloads it where it is wanted. The texts of the licenses are beside this file, or in `named/`. Each folder in the image has a file that says more: `NOTICE.md` or `THIRD-PARTY-NOTICES.md`.

| Folder | What it does | From | License |
|---|---|---|---|
| `multilingual-e5-small` | makes vectors | [intfloat/multilingual-e5-small](https://huggingface.co/intfloat/multilingual-e5-small) | MIT |
| `ocr-ko` | reads pages that are pictures | finds lines with [PaddlePaddle/PP-OCRv5_mobile_det_onnx](https://huggingface.co/PaddlePaddle/PP-OCRv5_mobile_det_onnx), reads them with the Korean model of [monkt/paddleocr-onnx](https://huggingface.co/monkt/paddleocr-onnx), made from [PaddlePaddle/korean_PP-OCRv5_mobile_rec](https://huggingface.co/PaddlePaddle/korean_PP-OCRv5_mobile_rec) | Apache-2.0 |
| `bge-reranker-v2-m3` | orders results | [onnx-community/bge-reranker-v2-m3-ONNX](https://huggingface.co/onnx-community/bge-reranker-v2-m3-ONNX), made from [BAAI/bge-reranker-v2-m3](https://huggingface.co/BAAI/bge-reranker-v2-m3), where its tokenizer is from | Apache-2.0 |

The files of `ocr-ko`:

| File | Model | Obtained from | License |
|---|---|---|---|
| det.onnx | PP-OCRv5_mobile_det (ONNX) | PaddlePaddle/PP-OCRv5_mobile_det_onnx @ e6f4fa85f00e168c862bc462aebca69eef9b3d3d | Apache-2.0 |
| rec.onnx, dict.txt | korean_PP-OCRv5_mobile_rec (ONNX, converted by a third party) | monkt/paddleocr-onnx @ 7b02d0a30a07ba2b92ad1ff5a8941ae2c633de65 | Apache-2.0 |
