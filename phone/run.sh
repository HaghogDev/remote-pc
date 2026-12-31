#!/data/data/com.termux/files/usr/bin/bash
# Тримає бота запущеним. Код 3 означає, що перезапуск не допоможе.
LOG="$HOME/pcbot/bot.log"
termux-wake-lock
while true; do
  if [ -f "$LOG" ] && [ "$(stat -c %s "$LOG")" -gt 1000000 ]; then : > "$LOG"; fi
  code=0
  python "$HOME/pcbot/bot.py" >> "$LOG" 2>&1 || code=$?
  [ "$code" -eq 3 ] && exit 3
  sleep 5
done
