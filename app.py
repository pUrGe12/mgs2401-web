"""
app.py - minimal Flask server for the MGS2401 firmware coverage site.

  GET  /          -> the upload page
  POST /analyze   -> multipart 'firmware' ELF -> JSON coverage report

Local dev tool: it shells out to the local renode_portable (see mgs2401_runner).
Run:  python3 app.py   then open http://127.0.0.1:5000
"""

import os
import tempfile
import traceback

from flask import Flask, jsonify, request, send_from_directory

from mgs2401_runner import analyze, FirmwareError

HERE = os.path.dirname(os.path.abspath(__file__))
MAX_UPLOAD = 64 * 1024 * 1024  # 64 MB

app = Flask(__name__, static_folder=os.path.join(HERE, "static"), static_url_path="")
app.config["MAX_CONTENT_LENGTH"] = MAX_UPLOAD

# Allow a separately-hosted frontend (e.g. Vercel) to call /analyze. Set
# CORS_ORIGINS to a comma-separated list of allowed origins to enable it.
_cors = os.environ.get("CORS_ORIGINS")
if _cors:
    from flask_cors import CORS
    CORS(app, resources={r"/analyze": {"origins": [o.strip() for o in _cors.split(",")]}})


@app.route("/")
def index():
    return send_from_directory(app.static_folder, "index.html")


@app.route("/analyze", methods=["POST"])
def analyze_route():
    f = request.files.get("firmware")
    if f is None or f.filename == "":
        return jsonify({"ok": False, "error": "No firmware file was uploaded."}), 400

    fd, tmp = tempfile.mkstemp(prefix="mgs2401-upload-", suffix=".elf")
    try:
        with os.fdopen(fd, "wb") as out:
            f.save(out)
        report = analyze(tmp)
        report["filename"] = f.filename
        return jsonify(report)
    except FirmwareError as e:
        return jsonify({"ok": False, "error": str(e)}), 400
    except Exception:
        traceback.print_exc()
        return jsonify({"ok": False,
                        "error": "Internal error running the emulation. Check the server log."}), 500
    finally:
        try:
            os.remove(tmp)
        except OSError:
            pass


if __name__ == "__main__":
    port = int(os.environ.get("PORT", "5000"))
    app.run(host="127.0.0.1", port=port, debug=False, threaded=False)
