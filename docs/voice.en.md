# Conversation recorder

[🇷🇺 Русский](voice.md) · [Manual](README.en.md)

Records the microphone and whatever plays in the speakers or headphones, and turns the conversation into a text document
once you stop: who said what and when. It works with calls in any program, because the sound comes from Windows and not
from the messenger. Recordings and transcripts stay on this computer.

Open it with **Record a conversation** on Home, with the same item in the tray icon menu, or with
“🎙 Conversation recorder” on the Tools page (Media section).

## First run

1. Press **Install everything**. The program downloads the recognition engine and the speech models, checks every file
   against its SHA-256 checksum and transcribes a speech sample.
2. Once the sample is transcribed correctly, you see “All set: the models are installed and checked”. The same message arrives
   as a notification if the window is closed.

The program looks at the graphics card and decides what to download:

| Kit | When it is installed | Size |
|---|---|---|
| For the graphics card | NVIDIA GTX 16xx, RTX 20xx or newer, 4 GB of memory or more, driver 580 or newer | about 2 GB |
| For the processor | in all other cases | about 300 MB |

The graphics card tells voices apart much more accurately (see below). If the card fits but the driver is old or the Microsoft
Visual C++ package is missing, the window says so before the download. If the card fails while working, for example runs out of memory,
the processor transcribes the same recording and the window shows a warning.

Installation needs no administrator rights. An interrupted download resumes where it stopped. You can record before installing:
those recordings are transcribed on their own as soon as the models are ready.

## Recording

1. Check that “My microphone” and “Speaker sound” are ticked. The devices are the Windows defaults;
   pick others in the lists next to them.
2. Press **Start recording**. The bars on the right show how loud each track is. If a track is silent, a warning appears below
   them: usually the wrong device is selected or the microphone is muted.
3. Press **Stop**. Transcription starts at once, and a notification tells you when it is done.

“Pause” stops recording without splitting the conversation: the times in the document account for the break. You can close the window
and recording goes on. Exiting the program saves the recording and stops it. The tray icon is red while recording. If a recording
stops by itself or a conversation cannot be transcribed, a notification says so. The computer does not go to sleep from inactivity
while a recording or a transcription is running.

| Setting | What for |
|---|---|
| People in the speakers | if you know the number, set it: voices are told apart better than with “detect” |
| Several people at the microphone | splits the microphone into voices too, when you are not alone in the room |
| Show text as we speak | a draft during the conversation; who said what is only worked out after you stop |

## What you get

```text
Conversation recorded 22.12.2026 11:30
Length: 00:30:40
Speaking time: Anna (00:12:05), Me (00:09:41), Speaker 2 (00:04:10)

[00:00:01 · 11:30:01] Anna: Good afternoon. Can you hear me?
[00:00:07 · 11:30:07] Me: Yes, loud and clear.
```

The brackets hold the time from the start of the recording and the clock time. Everything said into the microphone is signed “Me”;
voices from the speakers are “Speaker 1”, “Speaker 2” in the order they appear. **Names…** replaces them with real names and shows
a phrase from each person so you can tell who it is; the document is updated.

Buttons above the text: Open document, Copy, Names…, Again (transcribe once more, for example with a different number of people),
In folder, Delete (to the Recycle Bin). If a repeated transcription fails or is cancelled, the previous text stays.

Each recording has its own folder inside `Documents\SysDeck Voice`: the document `Conversation <date>.txt`, the tracks
`mic.wav` and `system.wav`, and the service files `session.json` and `transcript.json`. If OneDrive syncs Documents, the folder is
created in the user profile instead, so that conversations do not go to the cloud. “Change…” picks another one. An hour of
conversation takes about 350 MB.

## How accurate it is

Two models were compared on the same Russian recordings. The number is the share of wrong words, lower is better:

| Model | Clean recording | Call quality | Other voices |
|---|---|---|---|
| **GigaAM v4** (chosen) | 3.2 % | 3.6 % | 3.3 % |
| NVIDIA Parakeet v3 | 11.2 % | 13.5 % | 9.2 % |

On the graphics card the same GigaAM runs in a more precise variant: 3.2 % on clean recordings, 3.7 % at call quality.
English speech gives 2.3 %.

Different models decide who is speaking. In five test conversations with two to five people, this much went to the wrong voice:

| Kit | Model | Share of time with the wrong voice |
|---|---|---|
| For the graphics card | NVIDIA Nemotron-3-Diarization | 0.4–0.7 %, the number of people is right in all five |
| For the processor | pyannote 3.0 and voice prints | 0.5–10 %, and in one recording three voices merged into two: 31 % |

The recordings were read aloud. A live conversation will have more mistakes: people speak fast, swallow words
and interrupt each other.

- **Simultaneous speech in the speakers is not separated.** If two people talk at once, the words go to one of them.
  You and the others do not get in each other's way: those are different tracks.
- **Similar voices may merge into one, and one voice may split into two**, more often on the processor. Set the number of people
  and press “Again”.
- The graphics card tells apart eight voices at most.
- **Speakers instead of headphones:** the microphone hears the other people too. The program recognises this echo and removes it,
  but headphones give a more reliable result.
- Russian and English speech are recognised.

## If something is wrong

| What you see | What to do |
|---|---|
| “The microphone is silent” | pick another microphone in the list, check the mute button on the headset |
| Windows denies access to the microphone | the “Open microphone settings” link next to the warning: allow desktop apps to use it |
| “The speakers are silent” | turn the Windows volume up: on many devices zero volume records silence, while quiet sound is raised by the program itself. If that does not help, pick the device the call plays through: the messenger may use its own |
| Installation stopped with an error | “Resume installation”: what is already downloaded is kept |
| The processor kit is installed although there is an NVIDIA card | the window gives the reason: an old card, too little memory, an old driver or no Visual C++ package. Fix the cause and open the window again; if the processor kit is already installed, press “Remove the models” first |
| “The graphics card failed” | the text is ready, the processor made it. Close games and programs that use video memory and press “Again” |
| “The text file was not written” | the document is open in another program, such as Word. Close it and press “Again”; the transcript itself is intact and visible in the window |
| “The disk cannot keep up with the sound” | the recordings folder is on a network, external or sleeping disk that did not respond for several minutes. What was recorded is kept; choose a folder on an internal disk |
| “Not transcribed” | the reason is written next to it; “Retry” starts again, the sound is intact |

If the computer shuts down during a recording, everything recorded up to that moment is kept: pick that conversation in the list and
press “Transcribe”. Only recordings made before the models were installed are transcribed by themselves. Starting needs
at least 500 MB of free disk space; recording stops by itself when less than 200 MB is left.

## Models and licences

| What | What for | Licence |
|---|---|---|
| [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) | the engine that runs the models | Apache 2.0 |
| [GigaAM v4](https://huggingface.co/ai-sage/GigaAM-v4) | speech recognition | MIT |
| [pyannote segmentation 3.0](https://huggingface.co/pyannote/segmentation-3.0) | where the speaker changes (processor) | MIT |
| [CAM++ (3D-Speaker)](https://github.com/modelscope/3D-Speaker) | voice prints (processor) | Apache 2.0 |
| [Nemotron-3-Diarization](https://huggingface.co/onnx-community/Nemotron-3-Diarization-ONNX) | who is speaking (graphics card) | OpenMDW 1.1 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) | runs the models on the graphics card | MIT |
| cuBLAS, cuDNN | NVIDIA libraries for the graphics card | NVIDIA licence |
| [Silero VAD](https://github.com/snakers4/silero-vad) | where there is speech | MIT |

They are not part of the program and are only downloaded when you press the button. “Remove the models” at the bottom of the window
frees the space; recordings and texts stay.

> Tell people that you are recording them: in many countries the law requires it.
