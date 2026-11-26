#!/usr/bin/env bash
# Builds a small, copyright-free DVD-Video image for testing:
#   - a top menu with three buttons that ends in an infinite still:
#       1 play, 2 play from chapter 2, 3 play with French audio and subtitles
#   - one 16:9 title of 30 seconds with three chapters, two audio tracks (English: a 440 Hz
#     tone, French: 880 Hz) and two subtitle tracks, which returns to the menu. Subtitles are white bars (English bottom left, French bottom right), on for
#     1.5 s out of every 2 s, so tests can find them in the picture without reading text.
# Needs: ffmpeg, dvdauthor (for dvdauthor + spumux), genisoimage.
# Usage: tools/make-test-dvd.sh [output.iso]
set -euo pipefail

out="$(realpath -m "${1:-test-dvd.iso}")"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"
export VIDEO_FORMAT=NTSC

box1="x=110:y=90:w=500:h=70"
box2="x=110:y=200:w=500:h=70"
box3="x=110:y=310:w=500:h=70"

# Feature: test pattern with a running clock and two audio tracks told apart by pitch.
ffmpeg -loglevel error -y \
  -f lavfi -i "testsrc2=size=720x480:rate=30000/1001:duration=30" \
  -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=30" \
  -f lavfi -i "sine=frequency=880:sample_rate=48000:duration=30" \
  -map 0:v -map 1:a -map 2:a \
  -target ntsc-dvd -aspect 16:9 feature_plain.mpg

# Two subtitle tracks, multiplexed in as DVD subpictures.
bar() {
  ffmpeg -loglevel error -y -f lavfi \
    -i "color=c=black@0.0:size=720x480,format=rgba,drawbox=$1:color=white@1.0:t=fill:replace=1" \
    -frames:v 1 "$2"
}
bar "x=100:y=380:w=200:h=40" sub_en.png
bar "x=420:y=380:w=200:h=40" sub_fr.png

subtitle_xml() {
  echo "<subpictures><stream>"
  for k in $(seq 0 14); do
    printf '  <spu start="00:00:%02d.20" end="00:00:%02d.70" image="%s"/>\n' $((k * 2)) $((k * 2 + 1)) "$1"
  done
  echo "</stream></subpictures>"
}
subtitle_xml sub_en.png > sub_en.xml
subtitle_xml sub_fr.png > sub_fr.xml
spumux -s 0 sub_en.xml < feature_plain.mpg > feature_en.mpg 2> spumux_en.log || { cat spumux_en.log; exit 1; }
spumux -s 1 sub_fr.xml < feature_en.mpg > feature.mpg 2> spumux_fr.log || { cat spumux_fr.log; exit 1; }

# Menu background: 4 seconds, two filled boxes where the buttons are, quiet tone.
ffmpeg -loglevel error -y \
  -f lavfi -i "color=c=0x202840:size=720x480:rate=30000/1001:duration=4,drawbox=${box1}:color=0x3355aa:t=fill,drawbox=${box2}:color=0x3355aa:t=fill,drawbox=${box3}:color=0x3355aa:t=fill" \
  -f lavfi -i "sine=frequency=220:sample_rate=48000:duration=4" \
  -target ntsc-dvd -aspect 4:3 menu_bg.mpg

# Button overlays for spumux: an outline per button, on a transparent canvas.
overlay() {
  ffmpeg -loglevel error -y -f lavfi \
    -i "color=c=black@0.0:size=720x480,format=rgba,drawbox=${box1}:color=$1:t=6:replace=1,drawbox=${box2}:color=$1:t=6:replace=1,drawbox=${box3}:color=$1:t=6:replace=1" \
    -frames:v 1 "$2"
}
overlay "yellow@1.0" highlight.png
overlay "red@1.0" select.png

cat > spumux.xml <<XML
<subpictures>
  <stream>
    <spu start="00:00:00.00" highlight="highlight.png" select="select.png"
         autooutline="infer" outlinewidth="8" autoorder="rows"/>
  </stream>
</subpictures>
XML
spumux spumux.xml < menu_bg.mpg > menu.mpg 2> spumux.log || { cat spumux.log; exit 1; }
grep -q "INFO: Autodetect 1" spumux.log || { echo "spumux found no buttons"; cat spumux.log; exit 1; }

cat > dvd.xml <<XML
<dvdauthor dest="disc">
  <vmgm>
    <menus>
      <video format="ntsc" aspect="4:3"/>
      <pgc entry="title" pause="inf">
        <button>g0=0; subtitle=0; audio=0; jump title 1;</button>
        <button>g0=2; subtitle=0; audio=0; jump title 1;</button>
        <button>g0=0; subtitle=65; audio=1; jump title 1;</button>
        <vob file="menu.mpg"/>
      </pgc>
    </menus>
  </vmgm>
  <titleset>
    <titles>
      <video format="ntsc" aspect="16:9" widescreen="nopanscan"/>
      <audio lang="en"/>
      <audio lang="fr"/>
      <subpicture lang="en"/>
      <subpicture lang="fr"/>
      <pgc>
        <pre>if (g0 eq 2) { g0=0; jump chapter 2; }</pre>
        <vob file="feature.mpg" chapters="0,10,20"/>
        <post>call vmgm menu 1;</post>
      </pgc>
    </titles>
  </titleset>
</dvdauthor>
XML
dvdauthor -x dvd.xml > dvdauthor.log 2>&1 || { cat dvdauthor.log; exit 1; }

genisoimage -quiet -dvd-video -V TESTDVD -o "$out" disc
echo "Wrote $out"
