;; Hello, in WebAssembly text: cliamp's plugin ABI 1 written by hand, so it runs without a
;; compiler. A Go or Rust plugin built with cliamp's SDK does the same with a few lines of code.
;;
;; The player calls cliamp_alloc(n) for a buffer, writes {"method":"...","params":...} into it,
;; then calls cliamp_handle(n), which answers {"result":...} or {"error":"..."} as a pointer
;; (high 32 bits) and a length (low 32). Host calls go out through cliamp.call and cliamp.read.
(module
  (import "cliamp" "call" (func $call (param i32 i32) (result i32)))
  (import "cliamp" "read" (func $read (param i32 i32) (result i32)))

  ;; 20 pages: texts below 64 KB, then the input (1 MB), the output and the host's reply.
  (memory (export "memory") 20)
  (global $input i32 (i32.const 65536))
  (global $output i32 (i32.const 1179648))
  (global $reply i32 (i32.const 1245184))

  (data (i32.const 256) "track.change")                                             ;; 12
  (data (i32.const 512) "command.count")                                            ;; 13
  (data (i32.const 768) "\"title\":\"")                                             ;; 9
  (data (i32.const 1024) "{\"method\":\"ui.message\",\"params\":{\"text\":\"Now playing: ") ;; 54
  (data (i32.const 1280) "\"}}")                                                    ;; 3
  (data (i32.const 1536) "{\"result\":")                                            ;; 10
  (data (i32.const 1792) "}")                                                       ;; 1
  (data (i32.const 2048) "{\"result\":true}")                                       ;; 15
  (data (i32.const 2304) "{\"error\":\"unknown method\"}")                          ;; 26

  (global $tracks (mut i32) (i32.const 0))

  ;; Nothing to set up; a Go or Rust runtime initialises itself here.
  (func (export "_initialize"))

  (func (export "cliamp_alloc") (param $size i32) (result i32)
    (global.get $input))

  ;; Do a and b (with their lengths) hold the same bytes?
  (func $same (param $a i32) (param $al i32) (param $b i32) (param $bl i32) (result i32) (local $i i32)
    (if (i32.ne (local.get $al) (local.get $bl)) (then (return (i32.const 0))))
    (block $done
      (loop $next
        (br_if $done (i32.ge_u (local.get $i) (local.get $al)))
        (if (i32.ne (i32.load8_u (i32.add (local.get $a) (local.get $i)))
                    (i32.load8_u (i32.add (local.get $b) (local.get $i))))
          (then (return (i32.const 0))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (i32.const 1))

  ;; Where needle starts in hay, or -1.
  (func $find (param $hay i32) (param $hl i32) (param $needle i32) (param $nl i32) (result i32) (local $i i32)
    (block $done
      (loop $next
        (br_if $done (i32.gt_s (i32.add (local.get $i) (local.get $nl)) (local.get $hl)))
        (if (call $same (i32.add (local.get $hay) (local.get $i)) (local.get $nl) (local.get $needle) (local.get $nl))
          (then (return (i32.add (local.get $hay) (local.get $i)))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $next)))
    (i32.const -1))

  ;; Copies len bytes to dst; returns where the copy ends.
  (func $put (param $dst i32) (param $src i32) (param $len i32) (result i32)
    (memory.copy (local.get $dst) (local.get $src) (local.get $len))
    (i32.add (local.get $dst) (local.get $len)))

  ;; Writes n in decimal at dst; returns where it ends.
  (func $decimal (param $dst i32) (param $n i32) (result i32) (local $digits i32) (local $i i32)
    (local.set $i (i32.const 3072)) ;; digits go backwards from here
    (loop $next
      (local.set $i (i32.sub (local.get $i) (i32.const 1)))
      (i32.store8 (local.get $i) (i32.add (i32.const 48) (i32.rem_u (local.get $n) (i32.const 10))))
      (local.set $n (i32.div_u (local.get $n) (i32.const 10)))
      (br_if $next (i32.ne (local.get $n) (i32.const 0))))
    (call $put (local.get $dst) (local.get $i) (i32.sub (i32.const 3072) (local.get $i))))

  ;; The answer: pointer in the high 32 bits, length in the low 32.
  (func $answer (param $at i32) (param $length i32) (result i64)
    (i64.or (i64.shl (i64.extend_i32_u (local.get $at)) (i64.const 32)) (i64.extend_i32_u (local.get $length))))

  (func (export "cliamp_handle") (param $size i32) (result i64)
    (local $method i32) (local $length i32) (local $title i32) (local $end i32) (local $out i32) (local $n i32)
    ;; The input is {"method":"NAME","params":...}: the name starts 11 bytes in.
    (local.set $method (i32.add (global.get $input) (i32.const 11)))
    (block $found
      (loop $scan
        (br_if $found (i32.eq (i32.load8_u (i32.add (local.get $method) (local.get $length))) (i32.const 34)))
        (local.set $length (i32.add (local.get $length) (i32.const 1)))
        (br $scan)))

    ;; track.change: count it, and show "Now playing: <title>".
    (if (call $same (local.get $method) (local.get $length) (i32.const 256) (i32.const 12))
      (then
        (global.set $tracks (i32.add (global.get $tracks) (i32.const 1)))
        (local.set $title (call $find (global.get $input) (local.get $size) (i32.const 768) (i32.const 9)))
        (if (i32.ge_s (local.get $title) (i32.const 0))
          (then
            ;; The title is still JSON-escaped, which is just what the message needs.
            (local.set $title (i32.add (local.get $title) (i32.const 9)))
            (local.set $end (local.get $title))
            (block $closed
              (loop $char
                (br_if $closed (i32.eq (i32.load8_u (local.get $end)) (i32.const 34)))
                (if (i32.eq (i32.load8_u (local.get $end)) (i32.const 92))
                  (then (local.set $end (i32.add (local.get $end) (i32.const 1)))))
                (local.set $end (i32.add (local.get $end) (i32.const 1)))
                (br $char)))
            (local.set $out (call $put (global.get $output) (i32.const 1024) (i32.const 54)))
            (local.set $out (call $put (local.get $out) (local.get $title) (i32.sub (local.get $end) (local.get $title))))
            (local.set $out (call $put (local.get $out) (i32.const 1280) (i32.const 3)))
            ;; Ask the host, then collect its reply (we don't need it).
            (local.set $n (call $call (global.get $output) (i32.sub (local.get $out) (global.get $output))))
            (drop (call $read (global.get $reply) (local.get $n)))))
        (return (call $answer (i32.const 2048) (i32.const 15)))))

    ;; command.count: {"result":N}
    (if (call $same (local.get $method) (local.get $length) (i32.const 512) (i32.const 13))
      (then
        (local.set $out (call $put (global.get $output) (i32.const 1536) (i32.const 10)))
        (local.set $out (call $decimal (local.get $out) (global.get $tracks)))
        (local.set $out (call $put (local.get $out) (i32.const 1792) (i32.const 1)))
        (return (call $answer (global.get $output) (i32.sub (local.get $out) (global.get $output))))))

    (call $answer (i32.const 2304) (i32.const 26)))
)
