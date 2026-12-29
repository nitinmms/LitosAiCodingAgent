# Voice Drive: podcasts you can talk to, and shows made for you

Built 2026-12-29. Not yet tried on a phone in a car. Builds on the phone-first app (docs/ReadMe_VoiceDrive_PhoneFirst.md): everything runs
on the phone, with no backend.

## 1. What it is

**A real podcast.** It plays; the driver says the wake word at any moment, it pauses, they talk about it, and it goes on.

> **Driver:** Hey Jarvis, play the latest Dwarkesh podcast.
> **Voice:** Playing Sergey Levine on robotics.
> *(It plays. Twenty minutes later:)*
> **Driver:** Hey Jarvis… what did he mean by the data flywheel?
> **Voice:** He argued that robots already at work collect the data that makes the next ones better…
> **Driver:** Carry on.
> *(It goes on from a few seconds back.)*

**A made show.** Two hosts, Maya and Arjun, talk through files and links the driver shared, a topic, a debate, their
week or the news. The driver breaks in the same way, and Maya answers as herself.

## 2. Decisions (user, 2026-12-29)

| Question | Answer |
|---|---|
| How to break in? | By voice, with the wake word. Buttons (wheel, screen) are only a backup. |
| Where podcasts come from | Apple's free directory search, then each show's own public feed. No account or key. |
| A finished show | It **asks before playing**. |
| Hosts | Maya and Arjun. |
| Which providers? | Everything works with only a Gemini key or only an OpenRouter key. With both, the one the driver talks through goes first and the other steps in when it fails. |
| Tied to the car? | **No.** Every feature works whether or not the phone is connected to a car. The old "Only listen in the car" setting was removed. |
| YouTube | Parked: there is no permitted way to get its audio. |

## 3. When it plays

One rule, in `ListeningController`: it plays only while the drive stands by, off a call, and the driver wants it on.

- Waking pauses it at once. The conversation closing, for whatever reason, brings it back about a second later, 6 s earlier.
- No live connection is open while it plays, so listening costs nothing.
- While something is on, the conversation closes after 15 s of quiet, or 8 s when nothing was said (a false wake).
- The wake word needs a score of 0.25 while something plays instead of the usual 0.5, because speech from the speakers
  hides it. A score of 0.1 or more dips the sound for 3 s, so a repeat is heard.
- A dropped signal is retried after 5, 15 and 40 s; then it stops, keeps the place and says so.

PC simulation of the wake word over a real episode (real detector, 25 phrases, four mixes):

| Voice against the podcast | Heard at 0.5 | Heard at 0.25 |
|---|---|---|
| Road noise only | 93% | 100% |
| Voice 10 dB louder | 86% | 94% |
| Voice 5 dB louder | 61% | 79% |
| Equally loud | 38% | 55% |
| Voice 5 dB quieter | 17% | 31% |

Indian English voices did clearly worse. The best remaining fix is taking the podcast's own sound out of the microphone.
For now there is only a setting that turns on Android's echo cancelling (off; untested).

## 4. The `listen` tool

The live voice's own tool, answered on the phone: play, play_show, carry_on, pause, back, forward, go_to, find, recent,
episodes, status, change. Actions that play something close the conversation (`SessionEnd`): at once for "carry on", or
after the model has said what it is about to play. If the driver talks on, it stays open.

At each wake the instructions get: the title and place, the chapter, short notes on chapters heard, the titles still to
come, and the last five minutes of transcript. The voice must say whether an answer comes from the episode or from
outside it, must never speak as a podcast's hosts, and must not give away what comes later.

**Transcripts.** Dwarkesh publishes timed captions in the feed, in step with the audio. Lex Fridman publishes a
transcript page whose times leave the adverts out; chapter headings appear in both the feed and the page, so they put it
in step at no cost. Checked on real files: 6:32 and 7:54 out in two episodes, both corrected. With no transcript, or one
that may be out of step, the last 150 s of audio are fetched and transcribed when the driver breaks in.

## 5. Made shows

`make_show` (Litos) or the Listen screen. The material is read once into a list of facts, each with its source, and an
outline. Parts are written and voiced one ahead, so a show starts soon, unheard parts cost nothing, and the driver can
have the rest changed. The hosts state as fact only what is on the list.

- Several files and links together are fine. A link of which only the title could be read (a video, a page behind a
  sign-in) is refused, with the reason.
- "My week" uses the work log, never the diary.
- Voices: Gemini's speech model, straight from Google or through OpenRouter; else OpenAI's.
- Live, Maya keeps her voice only when the live model is Gemini straight from Google. Through OpenRouter another voice
  answers for her.

Estimated costs: a 10-minute show about $0.22 (about $0.43 from 1 January 2027); a full Lex Fridman episode with ten
minutes of talk about $0.40.

## 6. Screens

- **Listen**: now playing, find a podcast (with download), make a show, carry on listening.
- **Home, "What you can do"**: every feature, what to say, and any missing key. Hidden during a drive. The list is
  `AppFeatures.All`: add a line there with each new feature.

## 7. Not built

A monthly spending limit, a cost per episode, removing the podcast's sound from the microphone, a "Litos" wake word, and
podcast places and shows in the backup file.

## 8. To check in the car

1. How often "Hey Jarvis" is heard while a podcast plays, at a normal volume and a loud one; then again with the setting on.
2. The switch from talking back to the podcast: is the start clipped?
3. A phone call and a navigation prompt during a podcast.
4. A show from a shared file: break in, then ask for a change.
