# The models

The image of the server holds no model. `Dockerfile.model` builds an image of these, and `prepare-model` and `prepare-page-model` download them. The texts of the licenses are beside this file, or in `named/`.

| Folder | What it does | From | License |
|---|---|---|---|
| `multilingual-e5-small` | makes vectors | [intfloat/multilingual-e5-small](https://huggingface.co/intfloat/multilingual-e5-small) | MIT |
| `ocr-ko` | reads pages that are pictures | [monkt/paddleocr-onnx](https://huggingface.co/monkt/paddleocr-onnx), PaddleOCR as ONNX files | Apache-2.0 |
