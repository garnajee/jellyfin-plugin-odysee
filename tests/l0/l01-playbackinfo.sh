#!/usr/bin/env bash
# L0.1 part 2 + L0.2 (server side) + L0.4: PlaybackInfo (POST, h264 profile, then a profile without h264), GET
# PlaybackInfo, then the native relay request exactly as jellyfin-web builds it. Usage: l01-playbackinfo.sh ITEM_ID
set -euo pipefail
H="$(dirname "${BASH_SOURCE[0]}")/jf.sh"
ITEM="$1"
A="$(bash "$H" aid)"
SINCE="$(bash "$H" now)"
P_OK='{"DeviceProfile":{"MaxStreamingBitrate":120000000,"DirectPlayProfiles":[{"Container":"mp4,m4v","Type":"Video","VideoCodec":"h264","AudioCodec":"aac,mp3"}],"TranscodingProfiles":[{"Container":"ts","Type":"Video","VideoCodec":"h264","AudioCodec":"aac","Protocol":"hls","Context":"Streaming"}],"CodecProfiles":[],"SubtitleProfiles":[]}}'
P_NO='{"DeviceProfile":{"MaxStreamingBitrate":120000000,"DirectPlayProfiles":[{"Container":"webm","Type":"Video","VideoCodec":"vp9","AudioCodec":"opus"}],"TranscodingProfiles":[{"Container":"ts","Type":"Video","VideoCodec":"h264","AudioCodec":"aac","Protocol":"hls","Context":"Streaming"}],"CodecProfiles":[],"SubtitleProfiles":[]}}'
show() { jq -c '{ErrorCode,PlaySessionId:(.PlaySessionId!=null),N:(.MediaSources|length),Ids:(.MediaSources|map(.Id)),S:(.MediaSources|map({Protocol,Container,Path,IsRemote,DP:.SupportsDirectPlay,DS:.SupportsDirectStream,TC:.SupportsTranscoding,TUrl:.TranscodingUrl,Hdrs:.RequiredHttpHeaders,Codecs:(.MediaStreams|map(.Codec)),RunTimeTicks,Size}))}'; }
echo "== POST PlaybackInfo, h264 profile";      bash "$H" u POST "/Items/$ITEM/PlaybackInfo?userId=$A&autoOpenLiveStream=true&maxStreamingBitrate=120000000" "$P_OK" | tee /tmp/l0-pbi.json | show
echo "== POST PlaybackInfo, profile WITHOUT h264"; bash "$H" u POST "/Items/$ITEM/PlaybackInfo?userId=$A" "$P_NO" | show
echo "== GET PlaybackInfo (no profile)";          bash "$H" u GET "/Items/$ITEM/PlaybackInfo?userId=$A" | show
MSID="$(jq -r '.MediaSources[0].Id' /tmp/l0-pbi.json)"
TOK="$(bash "$H" atok)"
URL="http://127.0.0.1:8096/Videos/$ITEM/stream.mp4?Static=true&mediaSourceId=$MSID&deviceId=l0-web&ApiKey=$TOK"
echo "== native relay as built by jellyfin-web (ApiKey masked): /Videos/$ITEM/stream.mp4?Static=true&mediaSourceId=$MSID&deviceId=l0-web&ApiKey=***"
curl -s -o /dev/null -D /tmp/l0-h1.txt -H 'Range: bytes=0-1023' -w 'range 0-1023 -> %{http_code} %{size_download} bytes in %{time_total}s\n' "$URL"
grep -iE '^(content-range|content-type|accept-ranges|content-length)' /tmp/l0-h1.txt | tr -d '\r'
echo "== anonymous (no ApiKey)"
curl -s -o /dev/null -H 'Range: bytes=0-1023' -w 'anonymous -> %{http_code}\n' "http://127.0.0.1:8096/Videos/$ITEM/stream.mp4?Static=true&mediaSourceId=$MSID"
echo "== non-static (remux) with ApiKey"
curl -s -o /dev/null -w 'stream.mp4 without static -> %{http_code}\n' "http://127.0.0.1:8096/Videos/$ITEM/stream.mp4?mediaSourceId=$MSID&VideoCodec=h264&ApiKey=$TOK"
curl -s -o /dev/null -w 'master.m3u8 -> %{http_code}\n' "http://127.0.0.1:8096/Videos/$ITEM/master.m3u8?mediaSourceId=$MSID&ApiKey=$TOK"
echo "== server log since $SINCE"
bash "$H" log "L0-|ffprobe|ffmpeg" "$SINCE" | sed -E 's/^\[([^]]*)\] \[[A-Z]+\] \[[0-9]+\] [A-Za-z0-9.]+: /\1 /' | sed -E 's/ApiKey=[^& "]+/ApiKey=***/g' | cut -c1-420
