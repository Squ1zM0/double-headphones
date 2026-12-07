$exe = 'C:\Users\lkjhg\Apps\AudioBridge\audio-bridge.exe'
$log = 'C:\Users\lkjhg\Apps\AudioBridge\sender.out'
& $exe send --device 'CABLE Input' --host 10.0.0.36 --port 47777 *> $log
